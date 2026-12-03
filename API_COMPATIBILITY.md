# API compatibility (Gluroo and Nightscout)

Verified against [Gluroo's official GGC documentation](https://gluroo.com/support/gluroo-global-connect-ggc-nightscout-compatible-api/) on **October 15, 2026** (page updated September 24, 2026), before implementing retrieval.

Documented contract used by this application:

- Exact account origin: `https://<id>.ns.gluroo.com`.
- `GET /api/v1/entries.json?count=6` returns an array of CGM entries (about 30 minutes at Dexcom's 5-minute cadence, still one request per poll). `sgv` is integer mg/dL; `date` is epoch milliseconds. The extra entries are used only to compute the delta and short estimate and are not stored.
- Authentication: lowercase SHA-1 of the plain API Secret Token in the `api-secret` header. A copied API Secret Header can be used directly. Both credentials grant write access, although this app sends only GET requests.
- Prefer `direction`; numeric `trend` fallback uses Gluroo's 1–7 mapping. Missing or unrecognized trends show `?`.
- Minimum polling interval: two minutes. The shared daily budget is 5,000 requests per account, resetting at 00:00 UTC. HTTP 429 pauses until the next UTC day.
- GGC is experimental and has no live reading push support.

- `GET /api/v1/devicestatus.json?count=1` returns `[{"glurooIob":n,"glurooCob":n}]` (verified live 2026-11-20; no timestamp). Fetched at most every 10 minutes after a successful entries poll. A failure blanks IOB only.
- `GET /api/v1/treatments.json?count=5`, only on PCs without a local tconnectsync log, at the same 10-minute cadence, to estimate pump-data age.
- Entries polls are aligned to the CGM cycle (newest reading + 315 s; late reading retries at max(120 s, PollSeconds); no data or reading over 15 minutes old: 5 minutes; capped at 6 minutes). Typical per PC: about 300-400 entries + 144 devicestatus + up to 144 treatments, roughly 450-700 requests per UTC day; two PCs stay well under 5,000.

## Optional treatments check

`N8GlucoseOverlay.exe --treatments-check` is a one-off, manually started diagnostic. The overlay never runs it on its own.

- It sends one `GET /api/v1/treatments.json?count=100` to the documented treatments endpoint ("Insulin / carb / basal history"). It never posts, edits or deletes treatments.
- It will not run while the overlay is running. It also obeys the overlay's saved cooldown, authentication pause and 429 pause, and saves its request to that budget before sending.
- The response is summarised locally and the raw response is discarded. The report covers record types and counts, record ages, which fields are present, `enteredBy` values (email addresses hidden), and signs of automatic delivery. It never shows dose or carb amounts or notes. Responses over 1 MB are rejected.
- The report is saved as `treatments-check.txt` in the app's local data folder, or in the folder given with `--output`.
- Gluroo documents that GET /treatments omits sensor changes, site changes and several other event types.

## Fit to my data

The tray item **Fit estimate to my data…** (and the same button on Android) sends one `GET /api/v1/entries.json?count=<about 300 a day>&find[date][$gte]=<30 days ago, epoch ms>` when the user asks for it, with a 16 MB response limit and a 2-minute timeout. Only `sgv` entries are used; meter, calibration and other entries are skipped. It does not change the polling budget other than counting as one request. The readings are fitted in memory and discarded; only the fitted numbers are saved.

## Other Nightscout sites

Since 1.2.0 any HTTPS Nightscout site works, not only Gluroo. The same read-only endpoints are used (`entries`, `devicestatus`, and on PCs without tconnectsync, `treatments?count=5`).

- Address: `https://host[:port][/path]`. Plain HTTP, user info, queries, fragments, percent-escapes and any `api` path segment are refused.
- Credentials: the site's `API_SECRET` (sent as its SHA-1 in `api-secret`, as with Gluroo), or an access token from **Admin Tools**, sent as `Authorization: Bearer <token>` ([Nightscout API v1 security](https://github.com/nightscout/cgm-remote-monitor/wiki/API-v1-Security)). A token with only the **readable** role is enough and is the recommended choice, because the API secret grants write access.
- IOB: Gluroo `glurooIob`, Loop `loop.iob.iob`, or AndroidAPS/Trio/OpenAPS `openaps.iob.iob` from the newest device status.
- Gluroo's 5,000-a-day limit does not apply to other sites, but the same pacing (one poll per CGM reading, never closer than 2 minutes) is used everywhere.

## Verification boundary

Documentation compatibility is confirmed. Mocked HTTP tests exercise the implemented request, parser, authentication placement, errors, and response size limit. Native Windows checks exercise overlay behavior and encryption. The Gluroo path (api-secret header, entries, devicestatus, treatments, and the 30-day history request used by the fit) has run against a live Gluroo account since October 2026. **The Nightscout access-token path has been tested only against mocked responses**, not a live Nightscout site; the first connection in Settings verifies it, since a wrong token or role answers 401.

HTTPS certificate validation uses Windows defaults. Redirects are disabled. The application rejects plain HTTP, user info, query strings, fragments, percent-escapes and API paths in the site address, and asks for confirmation before sending a credential to any address outside Gluroo's documented hostname pattern. It never posts data, probes undocumented routes, bypasses certificate validation, or sends a credential in a query string. Error text and response bodies are not logged.

The application persists request cooldowns per origin before sending. Authentication failures pause until the connection credential changes. Network failures back off from two to fifteen minutes. Manual refresh respects these limits. Restarting preserves cooldowns and 429 pauses. Changing display settings does not reset the request budget.
