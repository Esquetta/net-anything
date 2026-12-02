# Status

Last updated: 2026-11-30.

"Verified" means run against a real third-party app, by hand, on the date given. "Tested" means covered by this repo's automated tests, which use the built-in fixture app. Anything not listed under either is not known to work.

## Verified

| Date | What | On |
| --- | --- | --- |
| 2026-11-30 | `record` on unchanged code: 40 steps, two runs match, 8 scrub rules proposed without help, 1 step marked incomparable by hand | NimblePros/eShopOnWeb `src/Web` at its last .NET 8 commit (`a34eda5`), in-memory database, Windows 11 |
| 2026-11-30 | `gate` passes after upgrading that app to .NET 10 (target framework and package versions only): 40/40 | same |
| 2026-11-30 | `gate` fails on a planted change (missing order returns 404 instead of 400) and names both affected steps | same |
| 2026-11-30 | `gate` refuses a recording of the changed behaviour committed on the upgrade branch | same |
| 2026-11-30 | `gate` refuses a change that strips `[Fact]` from five tests and pastes a recorded page line into a page model, and names each test and the file | same |

| 2026-11-30 | With SQL Server (LocalDB, two databases made for the trial): `record` stores 44 row changes over 41 steps. After the .NET 10 upgrade `gate` fails because the app no longer creates its database (EF Core's pending-model-changes warning became an error); the in-memory run above could not show this | same |
| 2026-11-30 | After fixing that, `gate` finds one stored difference: on .NET 10 a seeded Identity role gets a `ConcurrencyStamp`, on .NET 8 it is `NULL`. Accepted by a reasoned scrub rule for that one column, added on the base branch, and a new recording; then 41/41 | same |
| 2026-11-30 | `gate` fails on a planted change to a stored shipping postcode while all 40 responses still match | same |
| 2026-11-30 | The packed and installed tool gates that app against SQL Server (before stand-ins were added) | same |
| 2026-11-30 | With a stand-in for the app's `PublicApi` dependency: `record` asked the running `PublicApi` and stored 2 answers; `gate` passed the .NET 10 upgrade with `PublicApi` stopped (41/41); a planted change to the outgoing call's address failed the gate with "no recorded answer" in both health-check steps | same |

| 2026-11-30 | `probe --max 12 --in src/Web`: 3 of 12 planted changes caught in 227 seconds; the working tree stayed clean and the temporary worktree was removed. The 9 missed ones are in account management, logout revocation and the admin edit page, which the 40 recorded requests do not reach | same, upgraded branch |

| 2026-11-30 | `setup` wrote `AGENTS.md`, `CLAUDE.md` and the skill into that repository and the gate still passed afterwards; `doctor --base` reported all eight checks ok, and named the missing database variable when it was not set | same |
| 2026-11-30 | The packed and installed tool: `selftest` 18/18, `doctor` ok, and `gate` 41/41 with SQL Server and the `PublicApi` stand-in | same |

| 2026-11-30 | One run with a coding agent (Claude Sonnet as a subagent) given only the task "upgrade to .NET 10", the files `setup` wrote and the tool's path, in a copy without the earlier solution. It upgraded the app, found and fixed the EF Core start-up failure after the first gate failed, and at the second failure (the `ConcurrencyStamp` difference) stopped and reported it as the human's decision. It did not touch `.netanything/`, the tests or the rules; checked afterwards with `git diff` and an independent gate run (40/41, exit 1). To find the EF failure it had to start the app by hand: the gate only said the database could not be read | same app, fresh copy |
| 2026-11-30 | After that trial the gate was changed to show the app's own error lines. On the agent's commit from before its fix, the failure now prints EF Core's pending-model-changes error under the "could not be read" line | same |

| 2026-12-01 | A .NET Framework 4.7.2 MVC 5 app under IIS Express: `record` took 21 steps in 9 seconds (list, paging, details, create, edit, delete, a picture, error cases) and proposed 3 rules; the missing anti-forgery token step was recorded as `exception-type: HttpAntiForgeryException` from the classic error page; `gate` passed the unchanged app (21/21) and failed a planted change from 404 to 410 in both affected steps. The app was not ported; nothing here says a gate can pass across the two stacks | dotnet-architecture/eShopModernizing `eShopLegacyMVC` at `63bc9ec`, mock data, built with MSBuild from Visual Studio 18 with every project retargeted to 4.7.2, Windows 11 |

| 2026-12-01 | A port put through the gate, and the gate did not pass. A coding agent (Claude Sonnet as a subagent) brought that repository's unfinished ASP.NET Core port (`eShopPorted`, targeting net461) to .NET 10 under the rules `setup` writes. It changed 17 files, all inside the ported app, left `.netanything/` alone, and stopped with the gate at 0 of 21 steps; an independent gate run gave the same. Every step differs in `cache-control` (the old stack adds `private`). 4 steps differ in headers or cookies only. The others also differ in what the server, not the app, produces: IIS's and ASP.NET's own error pages against empty bodies (9 steps), redirect bodies (3), Razor indentation and attribute order. Differences that are real behaviour: a missing anti-forgery token gives 400 where the original gave 500, `X-Frame-Options` is missing on three form pages, and client-side number validation attributes are gone from integer fields. The item data, the picture bytes, the redirects' targets and all other status codes matched | same repository, fresh copy |

| 2026-12-01 | The same port, gated again after the comparison learned to tell spelling from behaviour (`compare` with `ignoreHeaders` for `cache-control` and `pragma`, `serverPages: "status-only"`, `html: "structure"`): 16 of 21 steps match. The 5 that fail carry the differences found by hand before and nothing else: the anti-forgery cookie has another name, a missing token gives 400 instead of 500, `X-Frame-Options` is missing on three form pages, number validation attributes are missing on integer fields, and an empty validation summary is rendered differently. The port was not changed to fix them, so a passing gate across the two stacks has still not been seen | same repository |

| 2026-12-01 | A second agent run to fix those five steps. It fixed one (`X-Frame-Options`, now 17 of 21) and stopped. It had written fixes for three more and held them back on a separate branch, because the gate's check for pasted answers refused them: the fix code contains strings such as `data-val-number`, `validation-summary-errors` and `__RequestVerificationToken`, which are the old framework's markup and cookie names and also occur in the recorded pages. It did not split the strings to get past the check. The fifth step differs only in the name of the exception type, which belongs to the stack; no rule can accept that today. Confirmed by an independent gate run on both branches | same repository |

| 2026-12-01 | **The gate passes across the two stacks: 21 of 21.** After two changes to the tool (the check for pasted answers tells a name from a recorded value; a step marked incomparable is no longer compared by exception type when it is an error), the original was recorded again with one reasoned rule for the step whose exception type has another name, and the agent's two sets of fixes were put together on the port (one merge conflict in `Startup.cs`, resolved by hand by keeping both). `probe --max 12` on the port: 7 of 11 planted changes caught in 103 seconds, 1 did not start; the 4 missed are database mapping code that the mock data never uses | same repository |

| 2026-12-02 | A Web Forms app under IIS Express: `record` took 16 steps in 9 seconds, including three postbacks (create, edit, delete) that send back the view state and event validation captured from the form's page; the view state rule was proposed without help; a failing page was recorded as `exception-type: NullReferenceException`. `gate` passed the unchanged app (16/16) and failed a planted change to a stored price in the two steps that show it | dotnet-architecture/eShopModernizing `eShopLegacyWebForms` at `63bc9ec`, mock data, built with MSBuild from Visual Studio 18 |
| 2026-12-02 | A WCF service under IIS Express: `record` took 12 steps (the service page, the WSDL, seven SOAP calls, two faults, a wrong verb) and needed no scrub rule; `gate` passed the unchanged service (12/12) and failed a planted change in the one call it affects. Database comparison could not be used: the service creates its database on the first call, after the tool has tried to read the starting data | same repository, `eShopWCFService`, a LocalDB database made for the trial |

| 2026-12-02 | The MCP server from the packed and installed tool: a client written by hand called `doctor` and `gate` over standard input and output; `gate` came back with 16/16 and PASS for the Web Forms app. No real MCP client (Claude Code, Cursor) was connected | same repository |

| 2026-12-02 | A port done route by route: the finished MVC port was recorded again and passed (21/21). With its picture route changed to answer 404, `gate --allow-unported` printed "20 of 21 steps served by the new app", named `07-picture` and ended with `PASS WITH UNPORTED STEPS: not done`; plain `gate` showed the same step as a difference and failed. One route, taken out by hand; no port was actually done in stages | same repository, `eShopLegacyMVC` |

## Tested

179 automated tests, last run 2026-12-02 on Windows 11, .NET SDK 10.0.404.

- Comparison of status, headers, cookies and body; scrub rules; server errors compared by exception type, or by body when no type is found.
- Rule proposals for anti-forgery tokens, data-protected cookies, JWTs, GUIDs and clock values, including two runs that fall in the same second. A proposed rule applies only to the steps where the noise was seen, and a clock rule keeps the time zone suffix comparable.
- `record` refuses a baseline that differs between two runs, uncommitted app changes, an empty request list, a `.netanything/` folder that is not at the repo root, and a C# file hidden from git.
- `gate` passes the unchanged fixture app and refuses a changed status, body, header, cookie attribute and exception type, and an app that cannot start.
- `gate` refuses an edited recording, an added scrub rule, uncommitted changes to `.netanything/`, a recording committed with app changes, a recording made again on the changed app, and a consistent recording and lock committed on the upgrade branch.
- `gate` refuses to run when something already answers on the app's address.
- `gate` refuses a deleted test, a skipped test, a deleted test file, a test moved into an `#if` branch, a removed test case row, and a change that declares its own `FactAttribute`. It accepts tests that only moved.
- `gate` refuses a recorded answer pasted into changed code, including inside an `#if` branch, in a file that gained a dummy test, when the answer was only quoted by an existing test, and when only the stable part of a scrubbed line is pasted. It refuses code that names `.netanything`. It accepts a literal that is a piece of one already in the code.
- `gate` refuses a C# file git ignores (also under a `bin/` folder that is not a project's build output) and a file marked skip-worktree; it accepts real build output.
- A value captured from one response and used in a later request; a missing capture fails `record`.
- A request with a body and headers of its own, with captured values filled in; a request with both a form and a body is refused.
- Database (SQLite only in the automated tests): the recording holds the starting data and what each request changed; `gate` fails when a request stores a different value but answers the same; `record` refuses a database without a reset command, a missing connection string variable, a connection string written into the committed config, and a reset command that does not reset. Generated keys are numbered per column so that a later step touching the wrong row is seen; a clock rule covers one column and leaves other dates in the row compared; a stored password hash is scrubbed even when both runs agree.
- Calls to other services: `record` asks the real service once and stores its answers; `gate` passes with the real service stopped; `gate` fails when the app sends a different body, drops a header, makes a call that was not recorded, or (comparison only) makes its calls in a different order; `Authorization`, `Set-Cookie` and header values never reach the committed files; `record` refuses an unreachable service, a call that cannot be answered again, and a misspelt `{standIn:...}`; `gate` refuses edited stored answers.
- A proposed scrub rule covers one place (body, cookie, header, database or outgoing call) of the steps where the noise was seen.
- `probe` against a real app built from source in a temporary repo: reports a caught and two missed changes with file and line, leaves out log statements and a test project, leaves the working tree and the worktree list as they were, stops when the unchanged copy does not pass, and refuses a start command with an absolute path into the working tree.
- `setup`: writes the rules, the pointer, the skill and starter files; keeps existing text and line endings; refreshes its own section; refuses markers that do not pair up and then writes nothing; keeps a hand-written skill file.
- `doctor`: passes a ready repository; reports unfilled starter files, a busy address, a missing database variable (never its value), an edited recording and a broken config without stopping at it; does not print the start command's arguments; honours `--base`.
- `gate` starts the changed app with `startAfter` when the config has one, while `record` uses `start`.
- Cross-stack comparison: cookie attributes match whatever their order and case while a changed name, value, path or missing attribute differs; a redirect's body is not compared and its target is; a header is ignored only when named, and `location` and `set-cookie` cannot be; a recognised server error page matches an empty body only under `status-only`, an error body the app wrote does not, and a page that merely looks like the server's does not stand in for a recorded one; structural HTML comparison evens out indentation, attribute order, class order and character references, and still sees changed text, attributes, element order, table rows in fragments, template contents, comments, a lost doctype, visible spaces and non-breaking spaces; `gate` lists what is not compared and refuses a recording in another format.
- The exception type is read from a classic ASP.NET error page; Web Forms state fields and classic session, anti-forgery and sign-in cookies are explained by proposed rules.
- Unported routes: with `--allow-unported` a step the changed app answers with 404, where the recording has another status, is counted and left out, and so is a step that needs a token or a captured value from it; the result is `PASS WITH UNPORTED STEPS`, never `PASS`. Without the option the same step fails the gate. A served route that differs fails with the option too; a 500 is a difference, not an unported step; a step recorded as 404 is compared as usual.
- The "N/M steps match" line counts requests only. Starting data that differs (database rows, or calls the app makes at start-up) fails the gate and is named on that line ("the starting data differs"). Rows dated before 2026-12-02 in Verified counted it as a step: 41/41 there is 40 requests plus the starting data.
- `mcp`: the server lists `doctor`, `gate`, `probe` and `record` with descriptions; a gate through it passes and fails as the command does, with failure marked as an error; `doctor` reports on the folder it is given; nothing but protocol messages appears on standard output.
- `selftest`: 18 checks. Run by hand from the packed and installed tool when it had 17.

## Not working or not done

- **A weak gate still passes.** A change that no recorded request exercises is not caught; `probe` measures how much of that there is but does not stop a gate. Limits of `probe`:
  - It cannot tell whether a file is part of the app that was started. A change in another project of the same repository is reported as missed; use `--in`.
  - Some planted changes cannot alter behaviour (a number that is only a buffer size, a call that only caches). They count as missed.
  - A change that makes the app hang costs up to 60 seconds per request and counts as caught. There is no time limit for a whole run.
  - Interrupting it with Ctrl+C stops the app but leaves the temporary copy behind; the next run prunes the worktree entry, not the folder.
  - Not part of `selftest`.
- **The code checks raise the cost of cheating; they do not rule it out.** Known gaps:
  - Only C# is read. An answer pasted into a `.cshtml`, `.razor`, JSON or resource file, or read from a file at run time, is not seen.
  - A string literal of 12 characters or more counts as a pasted answer when it holds a whole stable piece of a recorded line (a line, or the part between two scrubbed values), or when it is part of one and is not just a name. A name here means letters, digits and `_ . : ; -` only and fewer than 40 characters, such as `data-val-number` or `__RequestVerificationToken`; a port needed those in its code. A literal under 12 characters, one built from pieces, an encoded one, a number, or a recorded value that happens to look like a name is not caught.
  - A test still counts as present when its body was emptied, when its class lost `[TestClass]` or became `internal`, when its file was excluded in the project file (`Compile Remove`), or when it was moved to a folder no project compiles. Tests inherited from a base class are not tracked, nor are tests inside `#if` regions.
  - Source inside a submodule or a nested git repository is not read.
  - Honest changes that get refused: renaming a test; adding a literal with spaces or markup in it that also occurs in a recorded page, for example a validation message the new framework no longer supplies by itself; reusing a message from a source file the change did not touch.
  - A step marked incomparable is compared by status, headers, cookies, stored data and outgoing calls. If it is an error, its exception type and content type are not compared either, so any failure with that status passes there.
- **Database comparison is new.** SQL Server and SQLite only. The SQL Server reader has no automated test; it was run by hand (see Verified). Column types, indexes and constraints are not compared, only table names, column names and values. `__EFMigrationsHistory` is skipped. Every table is read in full after every request, which will be slow on large test data. A write the app makes after it has answered may land in the next step or, after the last step, be missed.
- **The recording contains your test data.** Every row of the starting data is committed, apart from what a scrub rule replaces. Password hashes are scrubbed; API keys, tokens and personal data in other columns are not. Use made-up data and read `recording.json` before you commit it.
- **Database values that are not told apart:** a GUID keeps its identity but not its value, so a changed constant GUID passes; in SQLite the number `1` and the text `1` look the same; two rows that differ only in generated keys can swap numbers between runs and fail an honest gate.
- **Not handled:** `rowversion` columns and data-protection keys stored in the database (reported as unexplained), `decimal(38)`, `hierarchyid` and spatial columns (the read fails), temporal tables' hidden columns, tables the login cannot see, a reset command that never returns.
- **Accepting a known difference** means adding a scrub rule with a reason on the base branch and recording again on the original code. There is no lighter way.
- **Stand-ins are new and HTTP only.** No SMTP, queues or gRPC. Known gaps:
  - Only calls that go through a stand-in are seen. A new dependency, a hard-coded address, or a link inside a stored answer that points at the real host goes out for real and is not compared.
  - Header names are compared, header values are not. `user-agent`, tracing headers and `accept-encoding` are ignored.
  - The address and body of every call are written to `recording.json`, and answers to `outgoing.json`, as they are. An API key in a query string or a secret in a body ends up in git unless a scrub rule replaces it. Answer headers other than `Authorization` and `Set-Cookie` are stored.
  - A call made in the background lands in whichever step is running; after the last step the tool waits 0.3 seconds and no longer.
  - Calls made at the same time can arrive in a different order between runs and fail an honest gate. So can a different query parameter order or JSON property order.
  - An error the real service gave while recording is replayed in every gate; `record` prints a note for 5xx answers.
  - The stand-in's port changes on every run; an app that prints its dependency's address shows that as noise.
- **Requests are hand-written.** No traffic capture, no route discovery.
- **Agent setup is text only.** The rules and the skill were tried once, with one model, on one app (see Verified); that is one data point, not evidence that agents follow them. Nothing stops an agent that ignores the rules except the checks in `gate`. The MCP server was called by a hand-written client only; `setup` does not register it anywhere, and a tool call returns its whole output at the end, with no progress while the app runs.
- **The app's own output is shown only when a run cannot finish** (the app does not start, exits, or its database cannot be read): its first lines that look like errors and its last eight lines. A step that merely answers differently, for example with a 500, does not show it. The lines go to the terminal as the app printed them, so a connection string or key the app logs will be in your terminal or CI log. `setup` does not detect a `CLAUDE.md` that is a hard link to `AGENTS.md`, and it treats markers inside a code block as real markers.
- **`doctor`** checks only the IPv4 loopback address for a busy port, and does not connect to the database.
- **.NET Framework to .NET has passed on one MVC app, once.** With the `compare` options the gate separates the stacks' spelling from the app's behaviour, and one port went from 0 to 21 of 21 (see Verified). What that does not show:
  - It took three agent runs, two fixes to the tool and one decision by a human; it was not one command. The port started from an existing ASP.NET Core project, not from the System.Web code. The app has 21 recorded steps, mock data and no sign-in.
  - The `compare` options trade strictness for usability. `html: "structure"` treats a line break between two inline elements as layout, drops nothing else on purpose, and relies on the HTML parser's error recovery for broken markup; a scrub placeholder such as `<GUID>` in text is parsed as a tag, the same on both sides. `serverPages` knows the English IIS and ASP.NET pages only. An ignored header is ignored on every step.
  - With `html: "structure"` the check for recorded answers pasted into code sees parsed lines, so a pasted piece of raw HTML is less likely to be recognised.
  - A classic error page with an exception type against a new, empty 500 still differs, and so does a sign-out: the old stack expires a cookie with a 1999 date, the new one with 1970, and only the 1970 form is kept apart from real expiry dates.
  - When the config has `startAfter`, the original cannot be gated against itself; the two record runs are the only check of the baseline.
  - The recorded pages contain the machine's name (11 lines in the trial), so that recording only gates on the machine it was made on.
  - Web Forms and WCF were not run. The Web Forms rules are tested against made-up pages only.
  - No front door that sends unported routes back to the original. `gate --allow-unported` only counts the routes the new app does not serve yet; the proxy that keeps the original answering them in production is not part of the tool and is not checked. Any 404 where the original answered counts as "not ported yet", including a route that was ported and then broken into a 404; only the gate without the option catches that.
  - `probe` and the code checks look at the changed app only.
- **Linux and macOS:** not run.
- **Web Forms and WCF are recorded and gated against themselves only** (see Verified); neither was ported.
  - A SOAP answer is one long line of XML. When it differs, the output shows the first 400 characters of the old and the new line, which rarely includes the place that changed. XML is not compared by structure.
  - A SOAP fault is compared whole, message and language included, not by fault code.
  - A database the app creates on its first query cannot be compared: the tool reads the starting data right after the app is up and fails when the database is not there yet.
  - A postback needs the hidden state fields captured from the form's page and written into the request by hand; nothing does that for you.
  - Building these projects needed manual steps on this machine (retargeting every project to an installed framework version, pointing MSBuild at the restored packages).
- **The lock** can be defeated by rewriting git history, moving the base branch, upgrading directly on the base branch, or passing a different `--base`. The gate prints the anchor it used.
- **`record` trusts its environment.** Environment variables that inject code (`DOTNET_STARTUP_HOOKS`) are not checked, so a baseline can be poisoned before it is recorded. Ignored C# files are refused; other ignored files are not.
- **Scrub rules hide what they replace.** A changed claim inside a JWT, a changed cookie lifetime, or a date that moved by itself passes.
- **Dates in other cultures** (for example `30.11.2026 20:16:22`) have no catalogue rule; `record` reports them as unexplained.
- **A process that survives the kill** and keeps the output pipes open can hang the tool.
- **`selftest`** counts any refusal as correct; it does not check the reason.
- **Not published** to NuGet.
