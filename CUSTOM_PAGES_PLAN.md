# Custom Pages — implementation plan

Goal: the trader can create named pages in the left sidebar, pin any chart / metric / indicator tile from
Overview, Analytics, or Indicators to one or more of those pages with a pin button in the tile's corner, and
reorder the tiles on a custom page by dragging (or with keyboard-accessible move buttons). Tiles on a
custom page are **live**. They show the same data as on their source page, under the current journal filter.

Read `AGENTS.md` first. It covers isolated builds, a disposable data dir, and smoke hosts on a unique port.

---

## 1. Decisions (already made; don't re-litigate)

| Topic | Decision | Why |
|---|---|---|
| Scope | Pages belong to a **journal** (`journal_id` FK, cascade delete). | Every URL and every tile is journal-scoped (`/journal/{id}/...`). The Tags feature also went per-journal. |
| How a tile renders on a custom page | **Client-side transclusion**: the custom page fetches each distinct source page's HTML once (`/journal/{id}/analytics?<filter>`), parses it with `DOMParser`, picks the pinned tiles out by key, imports them into the grid, then hydrates them (Plotly, info buttons, calendars). | Charts are already self-contained `<div data-plotly-chart="json">` nodes hydrated by `site.js`, and the calendars keep their data inside the card. There's precedent too: `updateEquityChart` in `site.js` already fetches HTML and pulls a chart out with `DOMParser`. The alternative, splitting `Analytics.cshtml` (1,257 lines, about 60 tiles) into server-rendered partials behind a tile registry, is a large, risky refactor. **Don't do it.** |
| Tile identity | Reuse the command-palette anchor scheme: `tf-command-{closest [id] section}-{slug(title)}` with a `-2`, `-3` suffix for duplicates, as computed by `assignCommandTargetIds()` in `wwwroot/js/command-palette.js`. Store it as `tile_key` together with a `source` page key. | It's already unique per page, already matches the server-side `CommandPaletteCatalog.Anchor`, and works the same on the live DOM and on a `DOMParser` document. If a title is renamed, the pin shows a "no longer available" placeholder (see §6.4). |
| Pinnable source pages | Allowlist: `overview`, `analytics`, `indicators`. | These are the tile-bearing report pages. Review, Daily Journal, and similar pages have date-specific charts that make no sense pinned. |
| Pinnable tiles | Whatever matches the existing palette selector list: `.tf-library-chart, .tf-chart-card, .tf-period-breakdown-card, .tf-metric, .tf-indicator-card, .tf-risk-discipline-score-card, .tf-edge-persistence-score-card`. | That covers every chart, every metric card, and every indicator card. Adding more later only means adding a selector or an opt-in `data-tile` attribute. |
| Tile width | Derived from the source node at render time: **wide** (`.tf-library-chart-wide`, or inside `.col-12`), **small** (`.tf-metric`, `.tf-indicator-card`), otherwise **half**. Not user-configurable in v1. | Keeps the layout sensible with no extra UI. |
| Sidebar placement | New **MY PAGES** group at the **top** of the nav list (above TRADE), with a `+` button in the group heading. | "Add a new page on the far left." |
| Reordering | An **Edit layout** mode with Pointer Events drag-and-drop (mouse, touch, pen) plus "Move earlier / Move later / Remove" buttons for the keyboard. Each change saves immediately. | No new JS dependency. Accessible. |
| Dependencies | **None added.** No SortableJS, no npm packages. | The repo vendors everything under `wwwroot/lib`, and the DnD needed is small. |

---

## 2. Data layer

### 2.1 Models — new `Core/CustomPageModels.cs`
```csharp
public sealed record CustomPage(Guid Id, Guid JournalId, string Name, int Position, int Revision, IReadOnlyList<CustomPageTile> Tiles);
public sealed record CustomPageTile(Guid Id, string TileKey, string Source, string Title, int Position);

public static class CustomPageSources
{
    // source key -> journal route segment
    public static readonly IReadOnlyDictionary<string, string> Routes = new Dictionary<string, string>(StringComparer.Ordinal)
    { ["overview"] = "overview", ["analytics"] = "analytics", ["indicators"] = "indicators" };
    public static bool IsKnown(string? source) => source is not null && Routes.ContainsKey(source);
    public static string Path(Guid journalId, string source) => $"/journal/{journalId:D}/{Routes[source]}";
}

public sealed class CustomPageConflictException(string message, int currentRevision) : InvalidOperationException(message)
{ public int CurrentRevision { get; } = currentRevision; }
```

### 2.2 Schema — new `Data/TradeFoundryDb.CustomPages.cs`
Model it on `Data/TradeFoundryDb.SavedFilters.cs`: same style, same name normalization, same limit checks inside a transaction.

```sql
CREATE TABLE IF NOT EXISTS custom_pages (
  id TEXT PRIMARY KEY,
  journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE,
  name TEXT NOT NULL,
  normalized_name TEXT NOT NULL,
  position INTEGER NOT NULL,
  revision INTEGER NOT NULL DEFAULT 1,
  created_utc TEXT NOT NULL,
  updated_utc TEXT NOT NULL,
  UNIQUE(journal_id, normalized_name));
CREATE TABLE IF NOT EXISTS custom_page_tiles (
  id TEXT PRIMARY KEY,
  page_id TEXT NOT NULL REFERENCES custom_pages(id) ON DELETE CASCADE,
  source TEXT NOT NULL,
  tile_key TEXT NOT NULL,
  title TEXT NOT NULL,
  position INTEGER NOT NULL,
  created_utc TEXT NOT NULL,
  UNIQUE(page_id, source, tile_key));
CREATE INDEX IF NOT EXISTS ix_custom_page_tiles_page ON custom_page_tiles(page_id, position);
```
- Call `InitializeCustomPages(connection)` from `Initialize` in `Data/TradeFoundryDb.cs`, next to `InitializeSavedFilters(connection)` (around line 184).
- **Bump `SchemaVersion` to 7** in `Data/TradeFoundryDb.Schema.cs` and add the remark `7: custom_pages and custom_page_tiles.` The doc comment there requires a bump for every new table. `SchemaVersionTests` reads the constant, so it needs no edit.
- Backups snapshot the whole SQLite file, so they need no change.

### 2.3 Constants and validation
- `CustomPageNameMaxLength = 40`, `CustomPageLimit = 30` per journal, `CustomPageTileLimit = 60` per page, `CustomPageTileTitleMaxLength = 120`.
- Name: collapse whitespace (`string.Join(' ', name.Split(null, RemoveEmptyEntries))`). Reject an empty name or one that's too long. Unique per journal ignoring case (`normalized_name = name.ToUpperInvariant()`), with the error "A page named “X” already exists."
- `source` must satisfy `CustomPageSources.IsKnown`.
- `tile_key` must match `^tf-command-[a-z0-9-]{1,150}$`.
- `title`: trim it and cut it to the max length. If it's empty, use the key.
- Failures throw `InvalidOperationException` with a user-facing message, as the saved-filter code does.

### 2.4 Methods (every one is journal-scoped; a page id from another journal behaves as not found)
- `IReadOnlyList<CustomPage> GetCustomPages(Guid journalId)` returns the pages ordered by `position, created_utc`, each with its tiles ordered by `position`. Use two queries (pages, then all tiles for those pages), not N+1. The layout calls this on every request, so keep it cheap.
- `CustomPage? GetCustomPage(Guid journalId, Guid pageId)`
- `CustomPage CreateCustomPage(Guid journalId, string name)` appends at `MAX(position)+1`.
- `CustomPage RenameCustomPage(Guid journalId, Guid pageId, string name)` bumps the revision.
- `bool DeleteCustomPage(Guid journalId, Guid pageId)` (the tiles cascade).
- `CustomPage PinTile(Guid journalId, Guid pageId, string source, string tileKey, string title)` is **idempotent**: if the tile is already pinned it returns the page unchanged. Otherwise it appends at `MAX(position)+1`, enforces the tile limit, and bumps the revision.
- `CustomPage UnpinTile(Guid journalId, Guid pageId, string source, string tileKey)` is idempotent and bumps the revision when it removes something.
- `CustomPage ReorderTiles(Guid journalId, Guid pageId, IReadOnlyList<Guid> orderedTileIds, int expectedRevision)`
  - Throw `CustomPageConflictException` if `expectedRevision` doesn't match, **or** if the id set isn't exactly the page's current tile set (for example, another tab pinned or unpinned something).
  - Rewrite `position = index` for every tile in one transaction and bump the revision.

### 2.5 Tests — new `tests/TradeFoundry.Tests/CustomPagesTests.cs`
Use the fixture style of `JournalFilterTests.CreateFixture`: a temp directory, `new TradeFoundryDb(Options.Create(new StorageOptions{...}))`, `CreateOwner`, `CreateJournal`. Cover:
- create, list, rename, delete; whitespace collapsing; empty name, too long, and case-insensitive duplicate are rejected; page limit.
- isolation: journal B can't see, rename, delete, or pin into journal A's page.
- pin appends in order; pinning the same tile twice keeps one row; the same tile can go on two pages; unknown source and malformed key are rejected; tile limit.
- unpin removes the tile and bumps the revision; unpinning a missing tile is a no-op.
- reorder: a valid permutation persists and bumps the revision; a stale revision throws a conflict; a missing, extra, or foreign tile id throws a conflict.
- deleting a page removes its tiles. If the app has a journal delete path, also check that deleting the journal removes its pages.

---

## 3. HTTP surface — new `Pages/CustomPage.cshtml` + `Pages/CustomPage.cshtml.cs`

Route: `@page "/journal/{journalId:guid}/pages/{pageId:guid?}"`, `[Authorize]`, one model for both the view and the JSON handlers. Razor Pages validates antiforgery on POST by default. `wwwroot/js/tags.js` (`postForm`) shows how to send the token, and the layout's logout form guarantees a token exists on every page.

- `OnGet()`: with no `pageId`, redirect to the journal overview. If the page isn't found, `NotFound()`. Otherwise load it, call `JournalFilterRequest.Resolve(HttpContext, journal)` so the filter bar applies to this page, and set:
  - `ViewData["Title"] = page.Name`, `ViewData["PageKicker"] = "TRADEFOUNDRY / MY PAGES"`, `ViewData["ActiveNav"] = $"custom-page:{page.Id:D}"`
  - `ViewData["UsesPlotly"] = page.Tiles.Count > 0`
- JSON handlers. Each returns `{ page: PagePayload }` on success, `422 { message }` on validation errors, `409 { message, revision }` on a conflict, and `404` when the page is missing. Set `Cache-Control: no-store`.
  - `OnPostCreate(string? name)`
  - `OnPostRename(Guid pageId, string? name)`
  - `OnPostDelete(Guid pageId)` returns `{ redirect: "/journal/{id}/overview" }`.
  - `OnPostPin(Guid pageId, string? source, string? tileKey, string? title)`
  - `OnPostUnpin(Guid pageId, string? source, string? tileKey)`
  - `OnPostReorder(Guid pageId, List<Guid> tileIds, int revision)`
- `PagePayload = { id, name, url, revision, tiles: [{ id, source, tileKey, title, position }] }`, where `url = /journal/{journalId}/pages/{id}`.
- Handlers are posted to as `/journal/{journalId}/pages?handler=Pin` from any page. `pageId` goes in the form body.

### 3.1 View markup (shell only; tiles are filled in by JS)
```html
<div class="tf-custom-page-toolbar"> Edit layout toggle · ⋯ menu (Rename, Delete) </div>
<div class="tf-custom-grid" data-custom-page data-page-id="…" data-revision="…" data-journal-id="…">
  @foreach tile:
  <div class="tf-custom-tile is-loading" data-tile-id="…" data-tile-key="…" data-tile-source="…" data-tile-size="half">
    <div class="tf-custom-tile-placeholder"><span class="tf-card-title">@tile.Title</span><span>Loading…</span></div>
  </div>
</div>
```
Empty state (no tiles): explain that the trader pins tiles with the pin button on any chart, metric, or indicator, with links to Overview, Analytics, and Indicators.
Rename and Delete use small `<dialog>`s, styled like `tf-tag-dialog`. Delete asks for confirmation, then follows `redirect`.

---

## 4. Layout and sidebar — `Pages/Shared/_Layout.cshtml`

1. When `activeJournal is not null`, load `var customPages = Database.GetCustomPages(activeJournal.Id);`.
2. Add the group at the **top** of `<ul class="navbar-nav">`, before the `TRADE` heading:
   - `<li class="nav-item tf-nav-heading tf-nav-heading-action">MY PAGES <button type="button" class="tf-nav-add" data-custom-page-new aria-label="New page" title="New page">+</button></li>`
   - one `<li>` per page, built like the existing nav links: a layout-grid icon SVG, `nav-link-title` holding the name (ellipsis for long names, `title` attribute with the full name), and `active` when `activeNav == $"custom-page:{id:D}"`.
   - Give the `<ul>` holding the page links `data-custom-page-nav` so JS can add a new link without a reload.
   - With no pages, show only the heading with its `+`.
3. Emit the pin state for JS (System.Text.Json escapes `<`, `>`, and `&` by default; do it the same way as `tf-command-catalog`):
   ```html
   <script id="tf-custom-pages" type="application/json">{"endpoint":"/journal/{id}/pages","pages":[{"id":…,"name":…,"url":…,"tiles":[{"source":…,"tileKey":…}]}]}</script>
   ```
4. Mark pinnable source pages on `<body>` with `data-tile-source="overview|analytics|indicators"`, mapped from `activeNav` (`overview` → `overview`, `analysis` → `analytics`, `indicators` → `indicators`). Leave it empty on every other page.
5. Script order: add `<script src="~/js/tiles.js">` **before** `site.js`, and `<script src="~/js/custom-pages.js">` **after** `command-palette.js`, both only when authenticated with an active journal. New CSS goes in `wwwroot/css/custom-pages.css`, linked like `tags.css`.

---

## 5. Shared tile discovery and re-runnable hydration (refactor; no visible change)

### 5.1 New `wwwroot/js/tiles.js` exposing `window.TradeFoundryTiles`
Move these out of `command-palette.js` and have `command-palette.js` call the shared versions:
- `SELECTOR`: the selector list from `assignCommandTargetIds`.
- `slug(value)`: the current `commandSlug`.
- `titleOf(card)`: `card.querySelector(".tf-card-title, .tf-indicator-label, .tf-metric-label")?.textContent.trim()`.
- `assignIds(root = document)`: the current `assignCommandTargetIds` logic, made to work on any `Document`/`Element`. It **must skip** anything inside `[data-custom-page]` (otherwise it would rename transcluded tiles on the custom page) and anything inside `<dialog>`.
- `sizeOf(card)`: returns `"wide" | "half" | "small"` per §1.

The `DOMParser` document must produce **exactly** the same ids as the live page. Both run the same function over the same server markup, and nothing in the parsed document has been touched by JS, so they will. Keep it that way.

### 5.2 `wwwroot/js/site.js`: make the tile initializers root-scoped and idempotent, and expose `hydrate`
Add a `root = document` parameter and replace `document.querySelector(All)` with `root.querySelector(All)` in:
- `initializePlotlyCharts(root)`: already idempotent through `data-plotly-initialized`.
- `initializeChartInfo(root)`: **bug to fix**. It builds ids from the loop index (`chart-info-description-${index + 1}`), so calling it once per inserted batch produces duplicate ids. Use a module-level counter instead.
- `initializeSectionInfo(root)`: **bug to fix**. It has **no idempotency guard**, so running it twice binds two click handlers and the toggle cancels itself. Add a `data-section-info-initialized` guard. It looks the panel up with `document.getElementById`, which is fine.
- `initializeEquityToggle(root)`: already guarded.
- `initializePnlCalendar(root)`, `initializeMaeCalendar(root)`, `initializePeriodSummary(root)`: change the single `querySelector` to `root.querySelectorAll(...).forEach(...)` with a `data-*-initialized` guard per instance.

Then export: `window.TradeFoundry = Object.assign(window.TradeFoundry || {}, { hydrate(root) { …the calls above… } });`
`DOMContentLoaded` keeps calling the initializers with `document`, so existing pages behave exactly as before. **Check Overview, Analytics (every tab), and Indicators for regressions before moving on.**

---

## 6. JavaScript — new `wwwroot/js/custom-pages.js`

Write it as an IIFE in the style of `tags.js`. Read `#tf-custom-pages` into an in-memory `state` and keep it current after every successful POST. Use `postForm` semantics from `tags.js`: antiforgery token, `Accept: application/json`, and treat `response.redirected` as "session locked".

### 6.1 Pin button on source pages (`body[data-tile-source]` is set)
- Call `TradeFoundryTiles.assignIds(document)` (idempotent), then for each `document.querySelectorAll(SELECTOR)` tile inside `.page-body` that has an `id` and isn't in a dialog:
  - add the class `tf-tile-pinnable` and append a `<button type="button" class="tf-tile-pin d-print-none" data-tile-pin aria-haspopup="dialog" aria-expanded="false" aria-label="Pin “{title}” to a page">` containing a thumbtack SVG (outline when unpinned, filled when pinned).
  - add `is-pinned` when `(source, id)` appears on any page in `state`, and refresh it after changes.
- Clicking opens **one shared popover** (build it once, static `innerHTML`, all names set with `textContent`), anchored to the button:
  - Heading "Pin to page".
  - One checkbox per custom page, checked when this tile is on that page. Toggling it immediately POSTs `Pin` or `Unpin`. Update the UI optimistically and roll back, with an inline error, on failure.
  - "+ New page…" reveals a name input. Enter (or a Create button) POSTs `Create`, then `Pin`, inserts the new link into `[data-custom-page-nav]`, and checks the new row.
  - With no pages yet, open straight onto the name input.
  - Close on Esc, outside click, or scroll. Return focus to the pin button and keep `aria-expanded` in sync.
- Sidebar `+` (`[data-custom-page-new]`) opens a small name dialog. After `Create`, navigate to the new page's `url`.

### 6.2 Loading tiles on a custom page (`[data-custom-page]` exists)
1. Group the `.tf-custom-tile` nodes by `data-tile-source`.
2. For each source, in parallel: `fetch(CustomPageSources path + location.search, { credentials: "same-origin", cache: "no-store", headers: { Accept: "text/html" } })`. Forwarding `location.search` carries the journal filter. With no filter in the URL, the server falls back to the remembered filter cookie, the same way the source page itself does.
   - If `!response.ok || response.redirected`, set every tile from that source to the error state ("Couldn't load from {Analytics}. Reload to try again." or "Workspace is locked."). Don't throw.
3. `const doc = new DOMParser().parseFromString(html, "text/html"); TradeFoundryTiles.assignIds(doc);`
4. For each tile from that source, `const node = doc.getElementById(tileKey)`:
   - **Found**: `const clone = document.importNode(node, true)`. Remove the clone's `id` (keep it as `data-source-id`) so it can't collide. **Rebase URLs** against the source URL: every `a[href]` and `form[action]` gets `new URL(attr, sourceUrl).href` reduced to path+query+hash, and **every `<form>` without an `action` gets `action = sourceUrl`**. This matters because the Overview "Equity curve (Last 180)" toggle form has no action and would otherwise hit the custom page. Set `data-tile-size = TradeFoundryTiles.sizeOf(node)`, which must be computed on the *source* node because it checks ancestors. Replace the placeholder with the clone, wrapped in `.tf-custom-tile-content`, remove `is-loading`, and add the pin button (§6.1, which on this page opens the same popover).
   - **Not found**: show the placeholder state "Not available. It may have no data under the current filter, or it was renamed or removed." with a **Remove from page** button that POSTs `Unpin`.
5. After each source's batch is inserted, call `window.TradeFoundry.hydrate(grid)`.

The Analytics GET also runs its usual benchmark refresh (`OnGetAsync`). That's the same work as visiting the page, so accept it.

### 6.3 Edit layout and reorder
- The toolbar button toggles **Edit layout** / **Done** and adds `is-editing` on the grid.
- In edit mode each tile shows an overlay bar: drag handle (`⋮⋮`, `aria-label="Drag to reorder"`), **Move earlier**, **Move later**, **Remove**. `.is-editing .tf-custom-tile-content { pointer-events: none; }` stops Plotly hover and links from fighting the drag.
- Drag uses Pointer Events on the handle: `pointerdown` → `setPointerCapture`, add `is-dragging`. On `pointermove`, find the tile under the pointer with `document.elementFromPoint` (the dragged tile has `pointer-events: none` while dragging) and `insertBefore` the dragged tile before or after it, depending on whether the pointer is past the target's horizontal midpoint (or vertical, when the target is full width). `pointerup` or `pointercancel` ends the drag. Moving the DOM node keeps Plotly state. Call `Plotly.Plots.resize` on the moved tile's charts afterwards.
- Every completed move (drop, button, or remove) POSTs `Reorder` with the current DOM order of `data-tile-id` and `data-revision`, then stores the returned revision. On **409**, show "This page changed in another tab. Reloading…" and `location.reload()`. On any other failure, restore the last saved order and show an inline error.
- Announce moves in an `aria-live="polite"` region, e.g. "Moved Underwater net P&L to position 3 of 8." Keep focus on the button the trader pressed.
- Remove in edit mode POSTs `Unpin`, then drops the node. No reorder call is needed, because unpin bumps the revision and returns it.

### 6.4 Placeholders (renamed or missing tiles)
Keep `title` (the snapshot taken at pin time) for placeholders and pin menus. When a tile's heading is renamed in code in the future, add `data-tile-key-alias="old-key"` support only if it's actually needed. Out of scope for v1.

---

## 7. CSS — new `wwwroot/css/custom-pages.css`
- `.tf-custom-grid { display: grid; grid-template-columns: repeat(12, minmax(0, 1fr)); gap: 16px; }` with `[data-tile-size=small]` spanning 3, `half` spanning 6, and `wide` spanning 12. Below 992px small spans 6 and half spans 12; below 576px everything spans 12.
- `.tf-custom-tile > .tf-custom-tile-content > .tf-card` (and `.tf-indicator-card`): `margin: 0; height: 100%;`.
- `.tf-tile-pinnable { position: relative; }`. `.tf-tile-pin` is a 26px square, `position: absolute; top: 8px; right: 8px; z-index: 2`, using the surface background and `--tf-line` border. It sits at `opacity: 0` and shows on `:hover` / `:focus-within` of the tile, or always when `.is-pinned` (accent color) or under `@media (hover: none)`. Respect `prefers-reduced-motion`.
- Reserve space so the pin never covers header content: `.tf-tile-pinnable > .card-header { padding-right: 44px; }`, plus matching right padding on the first row of `.tf-metric .card-body` and `.tf-indicator-card .tf-indicator-label-row`. **Check visually** every tile type on all three source pages, especially cards with right-side header content: "Refresh data" on Strategy vs benchmark, the Equity (Last 180) toggle, and the "20-trade window" captions.
- The edit-mode overlay bar, `is-dragging` (lifted shadow, slight opacity), and the drop indicator use existing tokens (`--tf-line`, `--tf-surface`, accent). Keep to the dark theme already in `site.css`.
- Sidebar: `.tf-nav-heading-action` is a flex row with space-between, and `.tf-nav-add` is a small ghost button. Page names truncate with an ellipsis. Check that the collapsed and resized sidebar (`initializeSidebarResize` / `initializeSidebarVisibility`) still looks right.

---

## 8. Optional, last: command palette
In `command-palette.js`, append the custom pages from `#tf-custom-pages` to the catalog as `{ type: "navigate", title: name, category: "My pages", route: "/pages/{id}" }`. `localHref` prefixes `route` with `/journal/{journalId}`, so the route has to be journal-relative and must not be the full `url`. Skip this if it doesn't fit cleanly.

---

## 9. Steps (commit after each; each leaves the app working)
1. **Data layer + tests** (§2). `dotnet test` passes.
2. **Endpoints + page shell + sidebar group** (§3, §4.1–4.2). Create, rename, and delete work end to end, and pages show their empty state.
3. **Refactor**: `tiles.js` + root-scoped `hydrate` (§5). No visible change; regression-check Overview, Analytics, and Indicators.
4. **Pin button + popover** on source pages (§4.3–4.5, §6.1).
5. **Tile loading** on custom pages (§6.2) + CSS grid (§7).
6. **Edit layout**: drag, buttons, remove, conflict handling (§6.3).
7. Polish: visual pass, optional palette entry (§8), smoke test (§10).

## 10. Validation (follow AGENTS.md exactly)
- Build and test into a unique `.codex-build\<run>\` output. Run the host from that output on a unique port, with `Storage__DataDirectory` pointing at a fresh directory, `Benchmark__AutomaticRefresh=false`, and `Mcp__Enabled=false`. Import `Samples/NinjaTrader Executions Export.csv` (or `Samples/NinjaTrader Trades Export.csv`) so the report pages have data.
- Browser smoke checklist:
  - [ ] Sidebar `+` → name "Morning" → lands on the empty page; the link is active in the sidebar.
  - [ ] Pin with the corner pin button: 2 metrics from Overview, 3 charts from different Analytics tabs (including a calendar and "Equity curve (Last 180)"), and 2 indicator cards. Pin icons fill.
  - [ ] Create a second page from the popover's "New page…" and pin a tile that's already on page 1 to it as well.
  - [ ] Custom page: all tiles render with correct widths; Plotly charts draw and resize; info `i` toggles work (once per click); the P&L calendar drills into a month; the equity toggle switches the chart in place.
  - [ ] Change the journal filter on the custom page: tiles reload with the filtered data, and an empty filter shows the "Not available" placeholder rather than an error.
  - [ ] Edit layout: drag tiles across rows; use Move earlier/later from the keyboard; Remove; reload, and the order persists.
  - [ ] Two tabs: reorder in one, then reorder in the other, which gets the conflict message and reloads.
  - [ ] Rename the page (sidebar and title update) and delete it (redirects to Overview, link gone).
  - [ ] Narrow viewport (~400px): tiles stack, pin buttons stay visible, no horizontal scroll.
  - [ ] No console errors on Overview, Analytics, Indicators, or a custom page.
- Stop only the disposable host you started.

## 11. Out of scope for v1
User-chosen tile sizes; sidebar page reordering (the `position` column exists for it later); sharing pages across journals; pinning Review, Daily Journal, or Market Regime cards; a server-side `?tiles=` trim to avoid rendering the whole Analytics page for a few tiles (only add it if load time turns out to be a real problem); key aliases for renamed tiles.
