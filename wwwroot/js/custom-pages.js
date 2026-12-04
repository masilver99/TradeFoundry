// Custom pages: the pin button on report tiles, the sidebar's "new page" button, and the custom page
// itself, which copies each pinned tile out of its source page and lets the trader reorder them.
(() => {
  "use strict";

  const stateNode = document.getElementById("tf-custom-pages");
  const Tiles = window.TradeFoundryTiles;
  if (!stateNode || !Tiles) return;

  let state;
  try {
    state = JSON.parse(stateNode.textContent || "{}");
  } catch (error) {
    console.error("Custom pages could not be read.", error);
    return;
  }
  state.pages = Array.isArray(state.pages) ? state.pages : [];
  if (!state.endpoint) return;

  const PIN_ICON = '<svg xmlns="http://www.w3.org/2000/svg" width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path class="tf-tile-pin-head" d="M15 4.5l-4 4-4 1.5-1.5 1.5 7 7 1.5-1.5 1.5-4 4-4z"/><path d="M9 15l-4.5 4.5"/><path d="M14.5 4l5.5 5.5"/></svg>';
  const PAGE_ICON = '<svg xmlns="http://www.w3.org/2000/svg" class="icon" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="4" y="4" width="7" height="7" rx="1"/><rect x="13" y="4" width="7" height="7" rx="1"/><rect x="4" y="13" width="7" height="7" rx="1"/><rect x="13" y="13" width="7" height="7" rx="1"/></svg>';
  const SOURCE_LABELS = { overview: "Overview", analytics: "Analytics", indicators: "Indicators" };

  const make = (tag, className, text) => {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  };
  const antiforgeryToken = () => document.querySelector("input[name=__RequestVerificationToken]")?.value || "";

  async function post(handler, values) {
    const body = new URLSearchParams();
    for (const [key, value] of Array.isArray(values) ? values : Object.entries(values)) body.append(key, String(value ?? ""));
    body.set("__RequestVerificationToken", antiforgeryToken());
    let response;
    try {
      response = await fetch(`${state.endpoint}?handler=${handler}`, {
        method: "POST",
        body,
        credentials: "same-origin",
        headers: { Accept: "application/json", "X-Requested-With": "XMLHttpRequest" }
      });
    } catch {
      return { ok: false, status: 0, payload: {}, message: "TradeFoundry could not be reached. Try again." };
    }
    let payload = {};
    try { payload = await response.json(); } catch { /* the generic message below covers it */ }
    // An expired session redirects to the login page, which is a 200 but saved nothing.
    const ok = response.ok && !response.redirected;
    const message = ok ? "" : response.redirected ? "The workspace is locked. Unlock it and try again."
      : payload.message || (response.status === 404 ? "That page no longer exists. Reload to see your pages." : "That didn't save. Try again.");
    return { ok, status: response.status, payload, message };
  }

  // ----- shared state -----

  function storePage(page) {
    const index = state.pages.findIndex(item => item.id === page.id);
    if (index >= 0) state.pages[index] = page;
    else state.pages.push(page);
    refreshPinButtons();
  }

  const pagesWith = (source, tileKey) => state.pages.filter(page => page.tiles.some(tile => tile.source === source && tile.tileKey === tileKey));

  function addSidebarLink(page) {
    const nav = document.querySelector("[data-custom-page-nav]");
    if (!nav || nav.querySelector(`[data-custom-page-link="${page.id}"]`)) return;
    const item = make("li", "nav-item");
    const link = make("a", "nav-link");
    link.href = page.url;
    link.title = page.name;
    link.dataset.customPageLink = page.id;
    link.innerHTML = PAGE_ICON;
    link.append(make("span", "nav-link-title", page.name));
    item.append(link);
    nav.append(item);
  }

  // ----- name and confirm dialogs -----

  function openDialog({ title, label, value, submitLabel, danger, message, onSubmit }) {
    const dialog = make("dialog", "tf-tag-dialog tf-custom-page-dialog");
    dialog.dataset.notificationExclude = "";
    const form = make("form");
    form.method = "dialog";
    form.noValidate = true;
    const heading = make("h2", "tf-card-title", title);
    heading.id = `tf-custom-page-dialog-${Date.now()}`;
    dialog.setAttribute("aria-labelledby", heading.id);
    form.append(heading);
    let input = null;
    if (label) {
      const field = make("label", "tf-tag-field", label);
      input = make("input", "form-control");
      input.name = "name";
      input.maxLength = 40;
      input.autocomplete = "off";
      input.value = value || "";
      field.append(input);
      form.append(field);
    }
    if (message) form.append(make("p", "tf-custom-page-dialog-message", message));
    const error = make("p", "tf-tag-error");
    error.setAttribute("role", "alert");
    error.hidden = true;
    const actions = make("div", "tf-tag-dialog-actions");
    const cancel = make("button", "btn btn-outline-secondary", "Cancel");
    cancel.type = "button";
    const submit = make("button", `btn ${danger ? "btn-danger" : "btn-primary"}`, submitLabel);
    submit.type = "submit";
    actions.append(cancel, submit);
    form.append(error, actions);
    dialog.append(form);
    document.body.append(dialog);

    const close = () => { dialog.close(); dialog.remove(); };
    cancel.addEventListener("click", close);
    dialog.addEventListener("cancel", event => { event.preventDefault(); close(); });
    form.addEventListener("submit", async event => {
      event.preventDefault();
      if (submit.disabled) return;
      submit.disabled = true;
      error.hidden = true;
      const problem = await onSubmit(input ? input.value : null);
      submit.disabled = false;
      if (problem) {
        error.textContent = problem;
        error.hidden = false;
        input?.focus();
      } else if (dialog.isConnected) {
        close();
      }
    });
    dialog.showModal();
    (input || submit).focus();
    input?.select();
  }

  function initializeNewPageButtons() {
    document.querySelectorAll("[data-custom-page-new]").forEach(button => button.addEventListener("click", () => {
      openDialog({
        title: "New page",
        label: "Page name",
        submitLabel: "Create page",
        onSubmit: async name => {
          const result = await post("Create", { name });
          if (!result.ok) return result.message;
          window.location.href = result.payload.page.url;
          return null;
        }
      });
    }));
  }

  // ----- pin button and menu -----

  let popover = null;
  let context = null;

  function buildPopover() {
    const node = make("div", "tf-pin-popover");
    node.setAttribute("role", "dialog");
    node.setAttribute("aria-label", "Pin to page");
    node.hidden = true;
    // Static markup only; page names are always written with textContent.
    node.innerHTML = `
      <div class="tf-pin-popover-heading">Pin to page</div>
      <div class="tf-pin-popover-list" data-pin-list></div>
      <p class="tf-pin-popover-error" data-pin-error role="alert" hidden></p>
      <button type="button" class="tf-pin-popover-new" data-pin-new>+ New page…</button>
      <form class="tf-pin-popover-form" data-pin-form hidden novalidate>
        <label class="visually-hidden" for="tf-pin-new-name">New page name</label>
        <input id="tf-pin-new-name" class="form-control form-control-sm" maxlength="40" autocomplete="off" placeholder="Page name" data-pin-name>
        <button type="submit" class="btn btn-sm btn-primary">Create</button>
      </form>`;
    document.body.append(node);

    node.querySelector("[data-pin-new]").addEventListener("click", () => showNewPageForm(true));
    node.querySelector("[data-pin-form]").addEventListener("submit", async event => {
      event.preventDefault();
      const input = node.querySelector("[data-pin-name]");
      const submit = event.currentTarget.querySelector("button[type=submit]");
      if (!context || submit.disabled) return;
      submit.disabled = true;
      const created = await post("Create", { name: input.value });
      if (!created.ok) {
        submit.disabled = false;
        return showPopoverError(created.message);
      }
      storePage(created.payload.page);
      addSidebarLink(created.payload.page);
      const pinned = await pinTo(created.payload.page.id, true);
      submit.disabled = false;
      if (!pinned) return;
      input.value = "";
      showNewPageForm(false);
      renderPopoverList();
    });

    document.addEventListener("pointerdown", event => {
      if (popover.hidden || !context) return;
      if (popover.contains(event.target) || context.button.contains(event.target)) return;
      closePopover(false);
    }, true);
    document.addEventListener("keydown", event => {
      if (event.key === "Escape" && !popover.hidden) {
        event.preventDefault();
        closePopover(true);
      }
    });
    window.addEventListener("resize", () => closePopover(false));
    window.addEventListener("scroll", event => {
      if (!popover.hidden && !popover.contains(event.target)) closePopover(false);
    }, true);
    return node;
  }

  function showPopoverError(message) {
    const error = popover.querySelector("[data-pin-error]");
    error.textContent = message || "";
    error.hidden = !message;
  }

  function showNewPageForm(show) {
    popover.querySelector("[data-pin-form]").hidden = !show;
    popover.querySelector("[data-pin-new]").hidden = show;
    if (show) popover.querySelector("[data-pin-name]").focus();
  }

  function renderPopoverList() {
    const list = popover.querySelector("[data-pin-list]");
    list.replaceChildren();
    state.pages.forEach(page => {
      const label = make("label", "tf-pin-popover-option");
      const box = make("input", "form-check-input");
      box.type = "checkbox";
      box.checked = page.tiles.some(tile => tile.source === context.source && tile.tileKey === context.tileKey);
      box.addEventListener("change", async () => {
        box.disabled = true;
        const ok = await (box.checked ? pinTo(page.id, true) : pinTo(page.id, false));
        box.disabled = false;
        if (!ok) box.checked = !box.checked;
      });
      label.append(box, make("span", "", page.name));
      list.append(label);
    });
    list.hidden = state.pages.length === 0;
  }

  async function pinTo(pageId, pin) {
    showPopoverError("");
    const { source, tileKey, title } = context;
    const result = await post(pin ? "Pin" : "Unpin", { pageId, source, tileKey, title });
    if (!result.ok) {
      showPopoverError(result.message);
      return false;
    }
    storePage(result.payload.page);
    if (!pin) customPage?.tileRemoved(pageId, source, tileKey, result.payload.page.revision);
    return true;
  }

  function openPopover(button, source, tileKey, title) {
    popover ||= buildPopover();
    if (context?.button === button && !popover.hidden) return closePopover(true);
    closePopover(false);
    context = { button, source, tileKey, title };
    showPopoverError("");
    renderPopoverList();
    showNewPageForm(state.pages.length === 0);
    popover.hidden = false;
    button.setAttribute("aria-expanded", "true");

    const rect = button.getBoundingClientRect();
    const width = popover.offsetWidth;
    const height = popover.offsetHeight;
    const left = Math.max(8, Math.min(rect.right - width, window.innerWidth - width - 8));
    const below = rect.bottom + 6;
    const top = below + height > window.innerHeight - 8 ? Math.max(8, rect.top - height - 6) : below;
    popover.style.left = `${left}px`;
    popover.style.top = `${top}px`;
    if (state.pages.length) popover.querySelector("input[type=checkbox]")?.focus();
  }

  function closePopover(restoreFocus) {
    if (!popover || popover.hidden) return;
    popover.hidden = true;
    const button = context?.button;
    button?.setAttribute("aria-expanded", "false");
    context = null;
    if (restoreFocus && button?.isConnected) button.focus();
  }

  function createPinButton(host, source, tileKey, title) {
    const button = make("button", "tf-tile-pin d-print-none");
    button.type = "button";
    button.dataset.tilePin = "";
    button.dataset.pinSource = source;
    button.dataset.pinKey = tileKey;
    button.setAttribute("aria-haspopup", "dialog");
    button.setAttribute("aria-expanded", "false");
    button.setAttribute("aria-label", `Pin “${title}” to a page`);
    button.title = "Pin to a page";
    button.innerHTML = PIN_ICON;
    // Some tiles are links (the account balance card), so keep the click on the button.
    button.addEventListener("click", event => {
      event.preventDefault();
      event.stopPropagation();
      openPopover(button, source, tileKey, title);
    });
    host.classList.add("tf-tile-pinnable");
    host.append(button);
    updatePinButton(button);
    return button;
  }

  function updatePinButton(button) {
    const pinned = pagesWith(button.dataset.pinSource, button.dataset.pinKey).length > 0;
    button.classList.toggle("is-pinned", pinned);
    button.closest(".tf-tile-pinnable")?.classList.toggle("is-pinned", pinned);
  }

  function refreshPinButtons() {
    document.querySelectorAll("[data-tile-pin]").forEach(updatePinButton);
  }

  function decorateSourcePage() {
    const source = document.body.dataset.tileSource;
    if (!source) return;
    Tiles.assignIds(document);
    document.querySelectorAll(Tiles.SELECTOR).forEach(card => {
      if (!card.id || Tiles.isExcluded(card) || !card.closest(".page-body") || card.querySelector(":scope > [data-tile-pin]")) return;
      createPinButton(card, source, card.id, Tiles.titleOf(card));
    });
  }

  // ----- the custom page -----

  let customPage = null;

  function initializeCustomPage() {
    const grid = document.querySelector("[data-custom-page]");
    if (!grid) return null;
    const pageId = grid.dataset.pageId;
    const status = document.querySelector("[data-custom-page-status]");
    const live = document.querySelector("[data-custom-page-live]");
    const editButton = document.querySelector("[data-custom-page-edit]");
    const tiles = () => Array.from(grid.querySelectorAll(":scope > .tf-custom-tile"));
    const order = () => tiles().map(tile => tile.dataset.tileId);
    let savedOrder = order();
    let saving = Promise.resolve();
    let reloading = false;

    const setStatus = (message, tone) => {
      if (!status) return;
      status.textContent = message || "";
      status.dataset.tone = tone || "";
    };
    const announce = message => { if (live) live.textContent = message; };
    const titleOfTile = tile => tile.dataset.tileTitle || "Tile";

    function conflict() {
      if (reloading) return;
      reloading = true;
      setStatus("This page changed in another tab. Reloading…", "warning");
      window.setTimeout(() => window.location.reload(), 1200);
    }

    function setRevision(revision) {
      if (revision !== undefined) grid.dataset.revision = String(revision);
    }

    function restoreOrder(ids) {
      const byId = new Map(tiles().map(tile => [tile.dataset.tileId, tile]));
      ids.forEach(id => { const tile = byId.get(id); if (tile) grid.append(tile); });
    }

    function saveOrder() {
      saving = saving.then(async () => {
        const current = order();
        if (current.join() === savedOrder.join()) return;
        const values = current.map(id => ["tileIds", id]);
        values.push(["pageId", pageId], ["revision", grid.dataset.revision]);
        const result = await post("Reorder", values);
        if (result.ok) {
          savedOrder = current;
          setRevision(result.payload.page.revision);
          storePage(result.payload.page);
          setStatus("");
        } else if (result.status === 409) {
          conflict();
        } else {
          restoreOrder(savedOrder);
          setStatus(result.message, "error");
        }
      });
      return saving;
    }

    function removeTile(tile) {
      tile.querySelectorAll('[data-plotly-initialized="true"]').forEach(node => window.Plotly?.purge?.(node));
      tile.remove();
      savedOrder = savedOrder.filter(id => id !== tile.dataset.tileId);
      if (!tiles().length) window.location.reload();
    }

    async function unpin(tile) {
      const result = await post("Unpin", { pageId, source: tile.dataset.tileSource, tileKey: tile.dataset.tileKey });
      if (!result.ok) return setStatus(result.message, "error");
      setRevision(result.payload.page.revision);
      storePage(result.payload.page);
      announce(`Removed ${titleOfTile(tile)} from this page.`);
      removeTile(tile);
    }

    function resizeCharts(tile) {
      if (!window.Plotly?.Plots?.resize) return;
      tile.querySelectorAll('[data-plotly-initialized="true"]').forEach(node => window.Plotly.Plots.resize(node));
    }

    function announcePosition(tile) {
      const all = tiles();
      announce(`Moved ${titleOfTile(tile)} to position ${all.indexOf(tile) + 1} of ${all.length}.`);
    }

    function move(tile, offset) {
      const all = tiles();
      const index = all.indexOf(tile);
      const target = all[index + offset];
      if (!target) return;
      grid.insertBefore(tile, offset < 0 ? target : target.nextElementSibling);
      resizeCharts(tile);
      announcePosition(tile);
      saveOrder();
    }

    function addEditBar(tile) {
      const bar = make("div", "tf-custom-tile-edit d-print-none");
      const handle = make("button", "tf-custom-tile-handle");
      handle.type = "button";
      handle.setAttribute("aria-label", `Drag to reorder ${titleOfTile(tile)}`);
      handle.title = "Drag to reorder";
      handle.innerHTML = '<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><circle cx="9" cy="6" r="1.6"/><circle cx="15" cy="6" r="1.6"/><circle cx="9" cy="12" r="1.6"/><circle cx="15" cy="12" r="1.6"/><circle cx="9" cy="18" r="1.6"/><circle cx="15" cy="18" r="1.6"/></svg>';
      const earlier = make("button", "btn btn-sm btn-ghost-secondary", "← Earlier");
      earlier.type = "button";
      earlier.setAttribute("aria-label", `Move ${titleOfTile(tile)} earlier`);
      earlier.addEventListener("click", () => move(tile, -1));
      const later = make("button", "btn btn-sm btn-ghost-secondary", "Later →");
      later.type = "button";
      later.setAttribute("aria-label", `Move ${titleOfTile(tile)} later`);
      later.addEventListener("click", () => move(tile, 1));
      const remove = make("button", "btn btn-sm btn-ghost-danger", "Remove");
      remove.type = "button";
      remove.setAttribute("aria-label", `Remove ${titleOfTile(tile)} from this page`);
      remove.addEventListener("click", () => unpin(tile));
      bar.append(handle, make("span", "tf-custom-tile-edit-title", titleOfTile(tile)), earlier, later, remove);
      tile.prepend(bar);
      bindDrag(tile, handle);
    }

    function tileUnder(x, y, dragged) {
      return document.elementsFromPoint(x, y)
        .map(node => node.closest?.(".tf-custom-tile"))
        .find(node => node && node !== dragged && node.parentElement === grid) || null;
    }

    function bindDrag(tile, handle) {
      handle.addEventListener("pointerdown", event => {
        if (event.button !== 0 || !grid.classList.contains("is-editing")) return;
        event.preventDefault();
        const pointerId = event.pointerId;
        tile.classList.add("is-dragging");
        grid.classList.add("is-sorting");
        const startOrder = order().join();

        // Listen on window: moving the tile in the DOM releases any pointer capture on the handle.
        const onMove = moveEvent => {
          if (moveEvent.pointerId !== pointerId) return;
          const target = tileUnder(moveEvent.clientX, moveEvent.clientY, tile);
          if (!target) return;
          const rect = target.getBoundingClientRect();
          const fullWidth = rect.width > grid.clientWidth * 0.9;
          const after = fullWidth ? moveEvent.clientY > rect.top + rect.height / 2 : moveEvent.clientX > rect.left + rect.width / 2;
          // Skip moves that would leave the tile where it is, so the layout doesn't flicker back and forth.
          if (after && target.nextElementSibling === tile) return;
          if (!after && target.previousElementSibling === tile) return;
          grid.insertBefore(tile, after ? target.nextElementSibling : target);
        };
        const onEnd = endEvent => {
          if (endEvent.pointerId !== pointerId) return;
          window.removeEventListener("pointermove", onMove);
          window.removeEventListener("pointerup", onEnd);
          window.removeEventListener("pointercancel", onEnd);
          tile.classList.remove("is-dragging");
          grid.classList.remove("is-sorting");
          if (order().join() !== startOrder) {
            resizeCharts(tile);
            announcePosition(tile);
            saveOrder();
          }
        };
        window.addEventListener("pointermove", onMove);
        window.addEventListener("pointerup", onEnd);
        window.addEventListener("pointercancel", onEnd);
      });
    }

    function showMessage(tile, message, { removable }) {
      tile.classList.remove("is-loading");
      tile.classList.add("is-missing");
      const text = tile.querySelector("[data-tile-message]");
      if (text) text.textContent = message;
      if (removable && !tile.querySelector("[data-tile-remove]")) {
        const remove = make("button", "btn btn-sm btn-outline-secondary tf-custom-tile-remove", "Remove from page");
        remove.type = "button";
        remove.dataset.tileRemove = "";
        remove.addEventListener("click", () => unpin(tile));
        tile.querySelector(".tf-custom-tile-placeholder .card-body")?.append(remove);
      }
    }

    function rebase(clone, sourceUrl, sourcePath) {
      const local = url => (url.origin === window.location.origin ? `${url.pathname}${url.search}${url.hash}` : url.href);
      [clone, ...clone.querySelectorAll("a[href]")].forEach(link => {
        if (!link.matches?.("a[href]")) return;
        const raw = link.getAttribute("href");
        if (!raw || /^(javascript|mailto|tel):/i.test(raw)) return;
        link.setAttribute("href", local(new URL(raw, sourceUrl)));
      });
      [clone, ...clone.querySelectorAll("form")].forEach(form => {
        if (!form.matches?.("form")) return;
        const raw = form.getAttribute("action");
        // A form without an action posts to the page it is on, which here would be the custom page.
        form.setAttribute("action", raw ? local(new URL(raw, sourceUrl)) : sourcePath);
      });
    }

    async function loadSource(source, sourceTiles) {
      const label = SOURCE_LABELS[source] || source;
      const sourcePath = `/journal/${grid.dataset.journalId}/${source}${window.location.search}`;
      const sourceUrl = new URL(sourcePath, window.location.origin);
      let html;
      try {
        const response = await fetch(sourceUrl, { credentials: "same-origin", cache: "no-store", headers: { Accept: "text/html" } });
        if (response.redirected && /\/login/i.test(new URL(response.url).pathname)) {
          sourceTiles.forEach(tile => showMessage(tile, "The workspace is locked. Unlock it and reload.", { removable: false }));
          return;
        }
        if (!response.ok) throw new Error(`${response.status}`);
        html = await response.text();
      } catch (error) {
        console.error(`Custom page tiles from ${label} failed to load.`, error);
        sourceTiles.forEach(tile => showMessage(tile, `Couldn't load from ${label}. Reload to try again.`, { removable: false }));
        return;
      }

      const doc = new DOMParser().parseFromString(html, "text/html");
      Tiles.assignIds(doc);
      sourceTiles.forEach(tile => {
        const node = doc.getElementById(tile.dataset.tileKey);
        if (!node || !node.matches(Tiles.SELECTOR)) {
          showMessage(tile, `Not available. It may have no data under the current filter, or it was renamed or removed from ${label}.`, { removable: true });
          return;
        }
        const clone = document.importNode(node, true);
        clone.dataset.sourceId = clone.id;
        clone.removeAttribute("id");
        rebase(clone, sourceUrl, sourcePath);
        const content = make("div", "tf-custom-tile-content");
        content.append(clone);
        tile.dataset.tileSize = Tiles.sizeOf(node);
        tile.querySelector(".tf-custom-tile-placeholder")?.replaceWith(content);
        tile.classList.remove("is-loading");
      });
      window.TradeFoundry?.hydrate(grid);
    }

    // Pin buttons and edit bars go on the wrapper, never inside the copied tile (which may be a link).
    tiles().forEach(tile => {
      createPinButton(tile, tile.dataset.tileSource, tile.dataset.tileKey, titleOfTile(tile));
      addEditBar(tile);
    });

    const bySource = new Map();
    tiles().forEach(tile => {
      const source = tile.dataset.tileSource;
      if (!bySource.has(source)) bySource.set(source, []);
      bySource.get(source).push(tile);
    });
    bySource.forEach((sourceTiles, source) => loadSource(source, sourceTiles));

    editButton?.addEventListener("click", () => {
      const editing = !grid.classList.contains("is-editing");
      grid.classList.toggle("is-editing", editing);
      editButton.setAttribute("aria-pressed", String(editing));
      editButton.textContent = editing ? "Done" : "Edit layout";
      closePopover(false);
    });

    document.querySelector("[data-custom-page-rename]")?.addEventListener("click", () => openDialog({
      title: "Rename page",
      label: "Page name",
      value: grid.dataset.pageName,
      submitLabel: "Rename",
      onSubmit: async name => {
        const result = await post("Rename", { pageId, name });
        if (!result.ok) return result.message;
        const page = result.payload.page;
        storePage(page);
        grid.dataset.pageName = page.name;
        const heading = document.querySelector(".page-title");
        if (heading) heading.textContent = page.name;
        document.title = `${page.name} · TradeFoundry`;
        const link = document.querySelector(`[data-custom-page-link="${page.id}"]`);
        if (link) {
          link.title = page.name;
          const text = link.querySelector(".nav-link-title");
          if (text) text.textContent = page.name;
        }
        return null;
      }
    }));

    document.querySelector("[data-custom-page-delete]")?.addEventListener("click", () => openDialog({
      title: "Delete page",
      message: `Delete “${grid.dataset.pageName}”? Its pinned tiles stay on their own pages; only this page goes away.`,
      submitLabel: "Delete page",
      danger: true,
      onSubmit: async () => {
        const result = await post("Delete", { pageId });
        if (!result.ok) return result.message;
        window.location.href = result.payload.redirect;
        return null;
      }
    }));

    return {
      // Called when the pin menu unpins a tile; drops it here if it was on this page.
      tileRemoved(changedPageId, source, tileKey, revision) {
        if (changedPageId !== pageId) return;
        setRevision(revision);
        const tile = tiles().find(item => item.dataset.tileSource === source && item.dataset.tileKey === tileKey);
        if (tile) {
          closePopover(false);
          removeTile(tile);
        }
      }
    };
  }

  function initialize() {
    initializeNewPageButtons();
    decorateSourcePage();
    customPage = initializeCustomPage();
  }

  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", initialize);
  else initialize();
})();
