# Public journal

This separate .NET 10 Razor Pages application displays one journal's last published snapshot. It never connects to the private TradeFoundry instance or its journal database. The public reader and the private preview use the same renderer.

Everything needed to build and host the public site is in this directory:

- `App/` — the public Razor Pages application and publication API.
- `Contracts/` — the publication contract, validation, and renderer shared with TradeFoundry.
- `Dockerfile`, `.dockerignore`, `compose.yml`, and `Caddyfile` — standalone container build and HTTPS hosting.
- `compose.production.yml` and `deploy.sh` — Forgejo deployment behind the existing nginx-proxy at `trades.shaa.one`.

TradeFoundry's publishing UI, exporter, and integration tests remain in the main application. The public site builds using this directory as its Docker context; it does not need the rest of the repository.

## Trade permalinks and shared images (schema version 7)

Schema version 7 gives every published trade a stable, opaque `id` derived from its private review key. Republishing keeps the same ID, so links shared elsewhere keep working. `/trade/{id}` shows the trade's day with that trade open and describes the trade in the page's title, description and Open Graph tags. Each trade in the journal also has a **Link to this trade** link. Deploy the updated reader before publishing a schema-version-7 preview; versions 1 to 6 remain readable.

TradeFoundry's social sharing stores the images it posts on the public site, so platforms that fetch images by URL (Threads) can use them, and so trade and day pages get a preview image (`og:image`, `summary_large_image`). Images are kept apart from the publication snapshot and served at `/media/{id}.png` or `.jpg` with a one-day public cache. They require an active publication, and unpublishing deletes them.

## Analytics (schema versions 5 and 6)

Every publication shows trade statistics (expectancy, payoff, drawdown and recovery, streaks, green days, a result histogram and a rolling 20-trade win rate) and an Analysis section with breakdowns by setup, setup-rule adherence, symbol, direction and weekday, plus a monthly table. These are derived from the published trades, so they also appear for older snapshots.

Schema version 5 adds the data some of these need: exact entry and exit times and prices per trade (exact trade timing and the entry-hour breakdown), the account balance at the start of each month (monthly percentage returns), the imported benchmark's daily closes over the trading period with its comparison statistics, and, when **Publish tear-sheet indicators** is selected in the publishing settings, the risk and stability, core performance, trade dynamics, calendar and R-multiple indicator groups. Order-level execution data stays private.

Deploy the updated public reader before publishing a schema-version-5 preview; an older reader rejects it and keeps its current publication. Versions 1 to 4 remain readable.

Schema version 6 adds each trading day's estimated intraday low: the lowest running net P&L reached, combining results closed before each entry with that trade's maximum adverse excursion. The Performance section draws it as **Daily P&L and intraday low**, one range bar per day whose wick reaches the low. Days without recorded MAE publish no low and are left out of the chart. Deploy the updated reader before publishing a schema-version-6 preview; versions 1 to 5 remain readable.

## Trade setup information

Schema version 4 adds the free-text Setup label and attached setup names, assigned versions, primary/secondary roles, and criterion names, types, stages, and recorded results. These appear inside each trade accordion and the complete publication preview. The assigned historical version is exported, rather than the latest definition. Criterion notes, association notes, rule metadata, ratings, tags, and planning fields remain private. Trades without setup information display "Setup not recorded"; older publications identify setup data as not included.

Update the public reader before creating and publishing a fresh schema-version-4 preview. No existing publication is changed by local setup edits. Versions 1, 2, and 3 remain readable.

## Trade journal entries

Schema version 3 adds formatted trade journal entries and their referenced images. Public trades use keyboard-accessible accordions; the complete publishing preview opens every trade entry for inspection. Older schema versions 1 and 2 remain readable.

Update the public reader before publishing a new schema-version-3 snapshot. Then create a fresh preview in TradeFoundry, inspect the notes and images, and publish that exact snapshot. Existing publications remain unchanged until republished; an older reader rejects the new schema without replacing its current publication.

## Local development

Set `Publishing__Token` to a randomly generated secret of at least 32 characters and `Storage__DataDirectory` to an absolute writable directory, then run:

```powershell
$env:Publishing__Token = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$env:Storage__DataDirectory = 'C:\temp\tradefoundry-public-data'
dotnet run --project PublicJournal/App/TradeFoundry.PublicJournal.csproj --urls http://127.0.0.1:9080
```

In TradeFoundry, open **Publishing** for the journal. Save the destination and the same secret token, create a preview, inspect it, and select **Publish this exact snapshot**. Publishing includes the entire journal history, all daily writing, completed-trade journal notes, inline images referenced by those entries (including today's saved entries), exact trade execution times and prices, monthly opening balances and any imported benchmark series. Open trades, review ratings, tags, planning fields, imports, receipts, and unrelated attachments are excluded. No upload occurs until Publish is selected. Local edits require another preview and publication.

The **Title** setting supplies the public page heading instead of the private journal name. **Introduction** uses the Daily Journal formatting editor and Markdown shortcuts; its formatted HTML appears below the title and timezone. Existing plain-text introductions remain editable. Save settings and create a new preview after editing either field. Update both TradeFoundry and the public reader before publishing rich introductions; older readers reject snapshots containing the new introduction content field.

The private preview is stored beside publishing settings in `journal.db`; it contains the complete outgoing data and copied images. Tokens are protected using ASP.NET Data Protection. Preserve TradeFoundry's data-protection keys across restarts, container replacements, and restores, or re-enter the token. Preview content is not a live view of subsequent local edits. Saving settings clears the preview.

Trade rows offer **View chart**, opening a five-minute candlestick popup with price-anchored entry/exit triangles and a connecting line. Each chart publishes around 50 actual candles, expanding for longer trades (up to 2,000 candles). Five-minute bars are consolidated from finer imported data where available. Missing matching bars or executions display **Chart unavailable**. Charts contain only OHLCV data and the recorded trade prices; they never request data from the private journal. The chart scripts and TradingView Lightweight Charts 5.2.0 are bundled locally under `Contracts/Assets/` with their license and notice.

Update the public reader before publishing schema-version-2 snapshots, then create and publish a fresh preview to include charts. The updated reader still accepts version-1 snapshots; older publications remain readable and show no charts until republished.

## Docker and HTTPS

From `PublicJournal/`, create an ignored `.env` containing a strong `PUBLIC_JOURNAL_TOKEN` (generate with `openssl rand -hex 32`) and, when using the included HTTPS proxy, `PUBLIC_JOURNAL_DOMAIN=journal.example.com`. The explicit Compose project name `public-journal` preserves the volume names used by the previous deployment directory.

```sh
# Local loopback or an existing reverse proxy:
docker compose up -d --build journal
# Included HTTPS proxy; point the domain's DNS to this host and expose ports 80/443:
docker compose --profile https up -d --build
```

The application is reachable at `http://127.0.0.1:9080`; the optional Caddy proxy terminates HTTPS. Its [request body limit](https://caddyserver.com/docs/caddyfile/directives/request_body) matches the application's 128 MiB limit. When using another proxy, forward to that loopback address and allow request bodies up to 128 MiB with a generous upload timeout. Remote publishing requires HTTPS. HTTP publishing is accepted only for loopback destinations. Redirects are never followed with the publishing token; configure the final URL directly. Deploying or rotating the token requires recreating the journal container and saving the same token in TradeFoundry.

Canonical links, Open Graph URLs and the Atom feed at `/feed.xml` use the request host plus the scheme in `X-Forwarded-Proto` (Caddy sends it by default; add `proxy_set_header X-Forwarded-Proto $scheme;` to nginx). To pin the public address instead, set `Publishing__SiteUrl=https://journal.example.com/`.

The `/health` endpoint checks database availability and returns `{"status":"ok"}`. Publication logs contain snapshot IDs and revision numbers, not content or tokens. Treat container environment configuration as secret-bearing.

## Forgejo deployment to trades.shaa.one

The `deploy-public-journal` job in `.forgejo/workflows/container.yml` runs after the `publish` job has tested and published a `master` push, but only when that push changed something the public reader or its backend tests depend on (manual runs always deploy). It builds only the public reader for production, transfers the commit-tagged image over SSH, and deploys it in `/opt/trades` on the existing Docker host. The existing nginx-proxy and certificate companion provide HTTPS over the external `int` network; the production deployment does not start Caddy or bind host ports 80/443.

Configure these **TradeFoundry repository Actions values**:

| Kind | Name | Value |
| --- | --- | --- |
| Variable | `PUBLIC_JOURNAL_DEPLOY_USER` | SSH deployment account, normally `ubuntu` |
| Secret | `PUBLIC_JOURNAL_DEPLOY_SSH_KEY` | Dedicated deployment SSH private key authorized on the Docker host |
| Secret | `PUBLIC_JOURNAL_DEPLOY_KNOWN_HOSTS` | Verified SSH host-key entry for `trades.shaa.one` |
| Secret | `PUBLIC_JOURNAL_TOKEN` | The same publishing token saved in TradeFoundry |

Register a repository/organization Forgejo runner with the `docker` label and Docker build access. The host must have Docker Compose supporting `up --wait`, the external `int` network, and a deployment account able to create `/opt/trades` and use noninteractive `sudo docker`. `sudo` must permit the explicit `--preserve-env=IMAGE_TAG,PUBLIC_JOURNAL_TOKEN` invocation used by the deployment script.

The deployment script installs `nginx-vhost.conf` for `trades.shaa.one` into the confirmed proxy bind mount at `/home/ubuntu/docker/nginx/letsencrypt-vhost-d`, accepting 128 MiB bodies and a three-minute upload timeout. It validates and reloads nginx-proxy; the deployment account needs noninteractive sudo permission for these operations as well. Keep DNS pointed to the existing proxy host. Publishing credentials travel to the host through encrypted SSH stdin and become container environment configuration; they are not written into the repository or a deployment `.env`.

The production Compose project remains `public-journal`, with the persistent `public-journal_journal-data` volume. Deployments preserve the active publication and journal binding. Do not run `down -v`. Container readiness is checked with the app's `--health-check` mode, followed by an external HTTPS `/health` check. A failed deployment fails the workflow and retains the existing data; it does not reset the database or automatically roll back schemas. After a successful container readiness check, `/opt/trades/current-image-tag` records the activated commit tag.

For manual redeployment of a previously loaded image, use the same `deploy.sh` and supply the stored publishing token through stdin. The image archive is required by the script and is removed after deployment, so first save the desired image to `public-journal-sha-<commit>.tar.gz` in `/opt/trades`. Keep the matching Compose/script revision with any rollback procedure.

## Publication protocol v1

All `/api/v1/publication` operations require `Authorization: Bearer <token>`:

- **GET** returns `{ revision, boundJournalId, snapshotId, publishedUtc }`.
- **PUT** accepts `application/json` containing `{ expectedRevision, snapshot }`. `snapshot` follows `Contracts/Publication.cs`; image bytes use JSON base64. Uploads are limited to 128 MiB, each PNG/JPEG/WebP image to 10 MiB. The server verifies image signatures, content node types, references, and aggregate consistency before activation. Unknown fields and unsupported schema versions are rejected.
- **DELETE** accepts `{ expectedRevision, journalId, resetBinding: false }`. Unpublishing removes public data and image access but retains the journal binding. Explicitly setting `resetBinding: true` removes that binding too.

`/api/v1/share-media/{id}`, with the same bearer token, holds shared images. `id` is 32 lowercase hexadecimal digits chosen by the client:

- **PUT** accepts `{ contentType, content, tradeId?, date?, alt }`: a PNG or JPEG of at most 8 MB (base64 in JSON), optionally tied to one published trade ID or one trading day. It returns `{ id, url }` with the absolute image URL. Repeating the same ID with the same bytes succeeds; different bytes return HTTP 409. It needs an active publication and holds at most 20,000 images.
- **DELETE** removes one image.

Revisions advance on activation and unpublishing. Repeating the currently active snapshot ID with identical content succeeds without another revision, even if the first response was lost. Reusing an ID with different content, a stale revision, or a different journal returns HTTP 409. Refresh status after a timeout before retrying. After another publication or unpublishing, create a fresh preview. A first publish binds the website to that journal. To switch journals, unpublish with the reset-binding checkbox from the currently bound journal, then configure and preview the new journal.

Images are staged in the incoming snapshot and committed as SQLite BLOBs in the same transaction as metadata and writing. The database contains only the active publication, its binding, and revision. Failed parsing, validation, upload, or activation preserves the previous publication. Readers load a single snapshot per request. Calendar and pagination links carry its ID and return to the latest page when that publication has changed. Old image URLs become unavailable after replacement or unpublishing. Responses use `no-store`; already downloaded information cannot be recalled from visitors.

The dashboard's month is the month of the snapshot's journal-local `asOfDate`, labeled explicitly; it does not silently advance while the snapshot is stale. Net profit and the curve exclude cash flows. Calculated balance uses TradeFoundry's opening balance and cash-flow logic, including imported-baseline fallback. Unavailable balances and undefined win rate/profit factor are labeled unavailable. There are no live quotes, unrealized results, or automatic updates.

## Backup and restore

Back up the journal volume, which contains `publication.db`, its SQLite sidecar files when present, and all public image bytes. Stop only this service before filesystem copying, or use SQLite's online backup API; copying only the live main file can miss WAL transactions. Keep the Compose project/volume identity stable. Restore while the service is stopped, preserve permissions, then restart and check `/health`, the public page, and authenticated status. Keep the publishing token separately in your secret store. TradeFoundry's own backups (Settings > Backups) do not include this site: they cover the private journal, and carry the publishing token only when encrypted. If this volume is lost, republish from TradeFoundry instead of restoring it.

`docker compose down -v` deletes the journal and proxy volumes. Rebuilding a container without deleting its volumes preserves the published snapshot and binding.
