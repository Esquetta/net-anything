# Status

Last updated: 2026-11-30.

"Verified" means run against a real third-party app, by hand, on the date given. "Tested" means covered by this repo's automated tests, which use the built-in fixture app. Anything not listed under either is not known to work.

## Verified

| Date | What | On |
| --- | --- | --- |
| 2026-11-30 | `record` on unchanged code: 40 steps, two runs match, 8 scrub rules proposed without help, 1 step marked incomparable by hand | NimblePros/eShopOnWeb `src/Web` at its last .NET 8 commit (`a34eda5`), in-memory database, Windows 11 |
| 2026-11-30 | `gate` passes after upgrading that app to .NET 10 (target framework and package versions only): 40/40 | same |
| 2026-11-30 | `gate` fails on a planted change (missing order returns 404 instead of 400) and names both affected steps | same |
| 2026-11-30 | `gate` refuses a recording made again on the upgraded app | same |

## Tested

33 automated tests, last run 2026-11-30 on Windows 11, .NET SDK 10.0.404.

- Comparison of status, headers, cookies and body; scrub rules; server errors compared by exception type.
- Rule proposals for anti-forgery tokens, data-protected cookies, JWTs, GUIDs and clock values, including two runs that fall in the same second.
- `record` refuses a baseline that differs between two runs, and refuses uncommitted app changes.
- `gate` passes the unchanged fixture app and refuses a changed status, body, header, cookie attribute and exception type, and an app that cannot start.
- `gate` refuses an edited recording, an added scrub rule, uncommitted changes to `.netanything/`, a recording committed with app changes, and a recording made again on the changed app.
- A value captured from one response and used in a later request; a missing capture fails `record`.
- `selftest`: 11 checks, also run from the packed and installed tool.

## Not working or not done

- **Weak gates go unnoticed.** A change that no recorded request exercises passes. In a manual trial a rounding change in a basket total passed because no request produced a total with cents. Nothing measures this yet.
- **No check for recorded values pasted into code, or for deleted tests.**
- **No database dump** after a request; state is only seen through later requests.
- **No stand-ins for outgoing HTTP.** Calls to other services go out for real.
- **Requests are hand-written.** No traffic capture, no route discovery.
- **.NET Framework apps** (System.Web, WCF, WebForms): not attempted.
- **Linux and macOS:** not run.
- **JSON request bodies and custom request headers:** not supported; forms only.
- **The lock** can be defeated by rewriting git history or moving the base branch.
- **`selftest`** counts any refusal as correct; it does not check the reason.
- **Not published** to NuGet.
