# net-anything

Record how an app behaves, let your coding agent upgrade it, and gate on identical behaviour. For .NET.

Upgrade tooling stops at "it builds and the tests pass". `net-anything` records what the running app answered before the upgrade and refuses the upgrade until it answers the same way afterwards. It is a tool your agent drives; it never calls a model itself.

Status: early (0.1.3). It covers the HTTP responses of an app, the runs of a console program, what a worker service does after each trigger, calls into a library, or the windows of a desktop app, with what each step leaves in its database or files and the calls it makes to other HTTP services. It has been tried on an ASP.NET Core upgrade from .NET 8 to .NET 10, on one ASP.NET MVC 5 app ported to ASP.NET Core, and on a Web Forms app and a WCF service gated against themselves. See [docs/STATUS.md](https://github.com/Esquetta/net-anything/blob/main/docs/STATUS.md) for what is verified and what is not.

`record` and `gate` start your app and send it real requests. Run them on a copy, against a test database.

## How it works

1. Describe how to start the app and which requests to send, in `.netanything/`.
2. `net-anything record` on the original code. It starts the app twice, replays the requests, and explains the differences between the two runs (tokens, GUIDs, clocks, and the machine's name and time zone, which two runs on one machine cannot show) with scrub rules that each carry a reason. If two runs of the unchanged app still differ, nothing is recorded. A date that both runs agree on and that is today's, or a time with its date within a day of now (a file written today, the day in a file name), is not hidden; `record` prints a warning that names it.
3. Commit `.netanything/` by itself, on the base branch.
4. Upgrade the app on a branch. That branch must not touch `.netanything/`.
5. `net-anything gate`. Exit code 0 only if every recorded step still gets the same status, headers, cookies and body. Otherwise you get the differing lines per step.

```text
38/40 steps match.
=== 32-order-detail-missing
-status: 400
+status: 404
FAIL
```

A line longer than 400 characters is cut. When it first differs from the recorded line beyond the cut or in its last 20 characters, the surroundings of the first difference are printed after it, with the position.

## What the gate refuses

- A recording, request list, config or scrub rule edited after recording.
- A recording made again on the changed app, or any commit on the upgrade branch that touches `.netanything/`.
- A recording committed together with app changes.
- A test method that existed when you recorded and is now removed, skipped or ignored. Moving it to another file is fine; renaming it is not.
- A recorded response line that shows up as a new string literal in changed C# code.
- C# files that git ignores but the build would still compile. The projects are asked which those are (`dotnet msbuild`, without building): an ignored file no project compiles, such as another checkout kept in an ignored folder, is left alone. When the projects cannot say, every ignored C# file outside build output is refused: there is no project, one does not evaluate, one imports a file git ignores, a file a solution build imports by itself (`Directory.Solution.targets`, `after.App.sln.targets`) is ignored, or the change edits a project, an imported file or a solution by more than a target framework, a language version, a package version or a comment.
- Something already listening on the app's address: the tool only trusts a process it started.
- A step that could not run, or an app that does not start. That is a failure, not a skip.

Server errors are compared by exception type, not by message.

When a run cannot finish because the app does not start, exits, or cannot open its database, the failure is followed by the app's own error lines, so you do not have to start it by hand to see why.

`net-anything selftest` proves this on your machine: it records a built-in fixture app and runs 18 checks. The gate must pass the unchanged app and an app whose error message alone changed, and refuse eight planted faults and eight tampering attempts.

## Setup

Requires the .NET 10 SDK and git, and whatever your app itself needs to run: for an upgrade from .NET 8, the .NET 8 SDK or runtime too, because `record` runs the original code.

```text
dotnet tool install --global net-anything
net-anything selftest
```

Or from source:

```text
git clone https://github.com/Esquetta/net-anything
cd net-anything
dotnet pack src/NetAnything -o ./artifacts
dotnet tool install --global --add-source ./artifacts net-anything
```

Then, in the repository of the app:

```text
net-anything setup
net-anything doctor
```

`setup` tells your coding agent the rules. It writes a section into `AGENTS.md` (read by Codex, Cursor, Gemini CLI and OpenCode), a pointer to it in `CLAUDE.md`, a Claude Code skill in `.claude/skills/net-anything/`, and, when there is no `.netanything/` folder yet, a first draft of it (see below). Its sections sit between markers; running it again refreshes only those and leaves the rest of your files, their line endings included, as they are. A skill file you wrote yourself is not replaced.

`net-anything init` writes that draft by itself: `config.json` and `requests.json` made from what the repository shows, without running anything. It reads the project file to tell an HTTP app, a worker, a desktop app, a console program or a library, and fills in the build and start commands. For an HTTP app it adds a `GET` step for every route that needs no value (at most 25), read from the source as `coverage` reads them. In a repository with several projects it lists them and asks for `--project <path>`; test projects are left out. The draft is a start, not a recording plan: what a worker changes, the controls of a desktop app, the calls into a library, forms, sign-in and the test database are yours to add. It never writes over a `.netanything/` folder that is there.

The rules it gives the agent: the work is done when `gate` passes; never touch `.netanything/` or record again on changed code; when the gate fails, fix the app; a difference that looks harmless is reported to you, not accepted; and the `probe` result goes into the final report.

An agent that calls tools instead of running a shell can use the same commands over the Model Context Protocol. `net-anything mcp` serves `doctor`, `record`, `gate`, `coverage` and `probe` on standard input and output; a failed gate comes back marked as an error. For Claude Code, in `.mcp.json`:

```json
{ "mcpServers": { "net-anything": { "command": "net-anything", "args": ["mcp"] } } }
```

`doctor` checks what `record` and `gate` need (git, the SDK, the config, a free port, the database variables, an untouched recording) and says which part is missing. It does not start the app. Pass `--base <branch>` when your base branch is not the remote default, `main` or `master`.

`.netanything/config.json`:

```json
{
  "start": {
    "command": "dotnet",
    "args": ["run", "--project", "src/Web", "--no-launch-profile"],
    "environment": {
      "ASPNETCORE_ENVIRONMENT": "Development",
      "ASPNETCORE_URLS": "{baseUrl}"
    }
  },
  "baseUrl": "http://127.0.0.1:5106",
  "readyPath": "/",
  "readyTimeoutSeconds": 300
}
```

Use a start command that builds the current code, and point the app at a test database: `record` and `gate` run your real code.

`.netanything/requests.json` is one ordered list, replayed with one cookie jar and without following redirects:

```json
[
  { "id": "home", "method": "GET", "path": "/" },
  { "id": "add-to-basket", "method": "POST", "path": "/Basket", "antiforgeryFrom": "home", "form": { "id": "2" } },
  { "id": "order", "method": "GET", "path": "/orders/1", "capture": { "orderRef": "Order #(\\d+)" } },
  { "id": "receipt", "method": "GET", "path": "/receipts/{{orderRef}}" },
  { "id": "api-create", "method": "POST", "path": "/api/orders", "body": "{\"item\": 2, \"ref\": \"{{orderRef}}\"}" },
  { "id": "soap-call", "method": "POST", "path": "/Catalog.svc",
    "headers": { "Content-Type": "text/xml; charset=utf-8", "SOAPAction": "\"http://tempuri.org/ICatalog/GetItems\"" },
    "body": "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><GetItems xmlns=\"http://tempuri.org/\"/></s:Body></s:Envelope>" }
]
```

A step sends a `form` or a `body`, not both. A body is sent as JSON unless `headers` gives another content type.

### Console programs

For a program you run from the command line, each step is one run of it:

```json
{
  "kind": "console",
  "build": { "command": "dotnet", "args": ["build", "src/Cli", "-v", "q", "-nologo"] },
  "start": { "command": "dotnet", "args": ["run", "--project", "src/Cli", "--no-build", "--no-launch-profile", "--"] },
  "files": ["samples/"],
  "stepTimeoutSeconds": 60
}
```

```json
[
  { "id": "version", "args": ["--version"] },
  { "id": "check", "args": ["check", "samples/Order.cs"] },
  { "id": "from-stdin", "args": ["format"], "stdin": "class A{void B(){var x=1;}}" },
  { "id": "token", "args": ["login"], "environment": { "SHOP_USER": "test" }, "capture": { "token": "token: (\\S+)" } },
  { "id": "use-token", "args": ["orders", "--token", "{{token}}"] }
]
```

- Steps run in order, each a fresh process with the step's `args` after the start command's. They share the file system and the database, as requests share a cookie jar.
- Compared per step: the exit code, standard output and standard error line by line, what changed in the folders in `files` (text files line by line, others by hash, deletions), and databases and calls to other services as for an HTTP app. An unhandled exception is compared by its type; its message, stack trace and the runtime's exit code are not.
- The folders in `files` are put back as they were when all steps have run, not between steps: a later step finds what an earlier one wrote. `record` goes through the steps two or three times and `gate` once; each time starts from the same files, and your working tree stays clean. A file a program still holds open for writing, such as its log, is read as it is; one it shares with nobody is recorded as `could not be read`.
- A `command` that is a relative path (`src/Cli/bin/Release/net8.0/Cli.exe`; on Windows with either kind of slash) is found from the start's `workingDirectory`, which is the repository by default. A bare name such as `dotnet` is found on the `PATH`. This holds for `build`, `start`, `resetDatabase` and a worker step's `run`, in every kind.
- `build` runs once before the steps and its output is not recorded; `readyTimeoutSeconds` is how long it may take. Use it with `dotnet run --no-build`: `dotnet run` alone prints build warnings into the program's output.
- Links (symbolic links, junctions) in those folders are never followed, and a link the program makes is removed as a link. If the tool is interrupted, it puts the folders back before it exits.
- A step that runs longer than `stepTimeoutSeconds` fails.
- If the program prints in a different order from run to run (work done in parallel), `record` says so; give each step a smaller input.

### Worker services

A worker (a `BackgroundService` behind the Generic Host) is started once and runs through all steps. Each step sets it going; what it then changes is the step's behaviour:

```json
{
  "kind": "worker",
  "build": { "command": "dotnet", "args": ["build", "src/Worker", "-v", "q", "-nologo"] },
  "start": { "command": "dotnet", "args": ["run", "--project", "src/Worker", "--no-build", "--no-launch-profile"],
             "environment": { "Inbox": "../../trial/inbox" } },
  "readyLog": "Application started.",
  "files": ["trial/"],
  "databases": [ { "name": "orders", "provider": "sqlserver", "connectionStringVariable": "ORDERS_DB" } ],
  "quietMilliseconds": 2000,
  "stepTimeoutSeconds": 60,
  "compareLog": "^(warn|fail):"
}
```

```json
[
  { "id": "drop-order", "run": { "command": "cmd", "args": ["/c", "copy", "/Y", "samples\\order.csv", "trial\\inbox\\order.csv"] } },
  { "id": "publish", "run": { "command": "pwsh", "args": ["scripts/publish-test-message.ps1"] }, "waitForLog": "Handled order 42" }
]
```

- The worker is ready when a log line contains `readyLog` (default `Application started.`; a worker that filters Microsoft's log lines needs one of its own).
- A step runs a command (`run`) that sets the worker going: a file dropped into a folder it watches, a row inserted, a message published by your own script. A worker that serves HTTP can be sent requests as well (`baseUrl`). A command that exits with an error fails the step. Its output is not compared.
- After a step, the worker is done when nothing it is watched for changes during `quietMilliseconds`: the `databases`, the folders in `files` and the calls to `standIns`. Or the step names a log line to wait for (`waitForLog`). A worker that polls more slowly than `quietMilliseconds` needs a longer one or `waitForLog`.
- Compared per step: what changed in the databases, the files and the outgoing calls, and log lines matching `compareLog` (a line with its indented continuation is one entry). At the end the worker is asked to stop (Ctrl+C on Windows, SIGTERM elsewhere); what it does then is the step `(end)`.
- A config that watches nothing, or a recording in which no step changed anything watched, is refused: such a gate would pass anything.
- Work a timer starts on its own lands in whatever step it happens during, and two runs then differ. Switch such timers off, or make them long, in the environment you record in.

### Libraries

A class library has no program of its own; its behaviour is what its public API returns. Each step is one call into it:

```json
{
  "kind": "library",
  "build": { "command": "cmd", "args": ["/c", "dotnet build src/Lib -c Release -f net8.0 && dotnet build src/Lib -c Release -f net10.0"] },
  "assembly": "src/Lib/bin/Release/net8.0/Lib.dll",
  "assemblyAfter": "src/Lib/bin/Release/net10.0/Lib.dll"
}
```

```json
[
  { "id": "slug", "call": "Shop.Text.Slug", "args": ["Big Red Mug"] },
  { "id": "words-tr", "call": "Shop.Numbers.ToWords", "args": [1234, null], "signature": ["int", "CultureInfo"], "culture": "tr-TR" },
  { "id": "cart", "new": "Shop.Cart", "args": ["ana"], "save": "cart" },
  { "id": "add", "on": "cart", "call": "Add", "args": ["mug", 2] },
  { "id": "items", "on": "cart", "call": "Items" },
  { "id": "merge", "call": "Shop.Cart.Merge", "args": [{ "$saved": "cart" }, { "$saved": "cart" }] }
]
```

- Calls are made by a call host that ships with the tool, in a process of its own, on the runtime the library targets: the original on .NET 8, the upgrade on .NET 10. Recording a .NET 8 library needs the .NET 8 runtime installed.
- `net-anything calls` lists the public API the way steps name it: `call` for static methods and properties, `new` for constructors, `on` for members of a saved object.
- Arguments are JSON. An overload is chosen by the number and kinds of the arguments; optional parameters may be left out. When two overloads fit, the step is refused until `signature` names the parameter types (as `calls` prints them, such as `Nullable<int>`).
- Compared per call: the result as indented JSON (public properties and fields; the first 1000 items of a sequence, then the count and a hash of the rest), `out` and `ref` values, the type of an exception (not its message), and what the call printed. A result that cannot be written as JSON fails the step. Files, databases and calls to other services are compared as for console programs.
- The culture is invariant unless a step sets `culture`. Steps share one process: static state and saved objects carry over.
- A dependency the host cannot load fails the step. Packages are found through the library's `deps.json` in your NuGet folder; ASP.NET Core and Windows Desktop come from the installed runtime. An assembly that is in the runtime and also in one of those packages (a library on .NET 8 that refers to a newer `System.Text.Json`) is loaded once, the newer copy, as in an app that uses the library.

### Desktop apps

A WinForms or WPF app (or anything else Windows UI Automation can see) is driven through its windows. Each step is one action; its result is the app's window tree afterwards:

```json
{
  "kind": "desktop",
  "start": { "command": "src/Shop/bin/Release/net8.0-windows/Shop.exe" },
  "startAfter": { "command": "src/Shop/bin/Release/net10.0-windows/Shop.exe" },
  "readyWindow": "^Shop$",
  "files": ["out/"]
}
```

```json
[
  { "id": "name", "type": "NameBox", "text": "Mug" },
  { "id": "add", "click": "AddButton" },
  { "id": "gift", "check": "GiftCheck" },
  { "id": "size", "select": "SizeBox", "item": "Large" },
  { "id": "save", "menu": "File>Save" },
  { "id": "clear", "click": "ClearButton" },
  { "id": "confirm", "name": "Yes", "controlType": "Button", "window": "Confirm" }
]
```

- Actions: `click`, `type` (with `text`), `select` (with `item`), `check`, `uncheck`, `key` (`"Enter"`, `"Ctrl+S"`), `menu` (`"File>Save"`), `close`. The element is found by its automation id (a WinForms control's `Name`, a WPF `x:Name` or `AutomationProperties.AutomationId`), or by `name` and `controlType`, in the window named by `window` (a pattern for its title), otherwise in a dialog the app has open, otherwise in its main window.
- A relative `command` is found from the start's `workingDirectory` (the repository by default).
- After an action the step is done when the windows, and any databases, files and calls to stand-ins, stop changing for `quietMilliseconds` (default 1000), or when an element with the automation id `waitFor` shows.
- Compared per step: one line per element of the app's windows, with its type, automation id, name, value and state (checked, selected, expanded, disabled), and the rows of lists and tables. No pixels, positions or sizes. At the end the app's windows are asked to close; what the app does then (a "save changes?" question) is the step `(end)`.
- It needs an interactive Windows session. The app is started without taking the front, and whenever it comes forward outside an action that needs it (a dialog it shows, or a click on it while a run is going), the front goes back to your window. Clicks, typing into fields and combo boxes go through UI Automation and window messages and leave your own window alone; `menu`, `key`, other drop-down lists, and an element that can only be clicked with the mouse or typed into with keys, bring the app to the front for a moment and then give the front back. Set `NETANYTHING_SCREEN` (for example `2`) to have the app's windows put on another screen than the one you work on. Typing while a desktop gate runs can still reach the app in those moments. A window that does not give up the front (seen with a full-screen game; by Windows' rules also a program run as administrator and the lock screen) makes such a step fail, and the message says what was in front: the step is not sent to your window instead.

### When the changed app starts differently

A port from .NET Framework to .NET is a different project with a different start command. Give both before the port, so that both are locked with the recording:

```json
"start":      { "command": "powershell", "args": ["-NoProfile", "-Command", "& 'C:\\Program Files\\IIS Express\\iisexpress.exe' \"/path:$PWD\\src\\LegacyWeb\" /port:5107"] },
"startAfter": { "command": "dotnet", "args": ["run", "--project", "src/Web", "--no-launch-profile", "--", "--urls", "{baseUrl}"] }
```

`record` uses `start`; `gate` and `probe` use `startAfter`. So with `startAfter` (or a library's `assemblyAfter`) the unchanged code cannot be gated against itself: a `gate` starts the app with `startAfter`, never the code that was recorded. The two runs `record` compares are the only check of the baseline. A start command that does not build (IIS Express serves what is already compiled) means you build the original yourself before recording.

Two web stacks write the same behaviour differently, so a port fails every step unless you say which differences are not behaviour. Two are always evened out: the order and letter case of cookie attributes, and the body of a redirect (its status and target are compared). The rest is off until you switch it on, before recording:

```json
"compare": {
  "ignoreHeaders": ["cache-control", "pragma"],
  "serverPages": "status-only",
  "html": "structure"
}
```

- `ignoreHeaders`: these response headers are not compared. `location` and `set-cookie` cannot be listed.
- `serverPages: "status-only"`: an error whose recorded body is IIS's or ASP.NET's own error page, or empty, is compared by status code, and matches only an empty body afterwards. An error body your app wrote is still compared.
- `html: "structure"`: HTML is parsed and compared node by node. Indentation, attribute order, the order of class names and the form of character references no longer matter; elements, attributes and their values, comments, text and visible spaces still do.

Each option can hide a real change, which is why none is the default. They are locked with the recording, and every `gate` lists them under "not compared".

### A port done route by route

A large port is not finished in one change. While it is under way, the new app answers 404 for the routes it does not serve yet, and the gate can tell those apart from routes that are served but wrong:

```
net-anything gate --allow-unported
```

```
18 of 21 steps served by the new app.
  not ported yet: 07-picture, 15-edit-page, 16-edit
PASS WITH UNPORTED STEPS: not done. 3 steps are not ported yet; ...
```

A step is "not ported yet" when the new app answers 404 and the recording has another status, or when it could not be sent because it needs a token or a captured value from such a step. Those steps are left out; every other step is compared as usual, and a route that answers anything else (a 500, a wrong page) fails. The exit code is 0 so that a script or an agent can check work under way, but the line is never a bare `PASS`. The work is done when `net-anything gate` passes without the option; there, a missing route is a difference like any other.

The gate does not start the original app and does not send requests to it. If production runs both apps behind a proxy during the port, that proxy is yours to set up and is not checked here. A step that reads what an unported step would have stored (a list after a create that is not ported) differs until both are ported.

### Databases

Add the app's test databases and `record` also stores, per step, which rows the request added, removed or changed. A request that answers the same but stores something else then fails the gate:

```text
=== 28-checkout-post
-database: catalog.Orders + Id=1, ..., ShipToAddress_ZipCode=44240
+database: catalog.Orders + Id=1, ..., ShipToAddress_ZipCode=44241
```

```json
"databases": [
  { "name": "catalog", "provider": "sqlserver", "connectionStringVariable": "ConnectionStrings__CatalogConnection" }
],
"resetDatabase": { "command": "sqlcmd", "args": ["-S", "(localdb)\\mssqllocaldb", "-b", "-i", "reset-test-db.sql"] }
```

- `provider` is `sqlserver`, `postgres` or `sqlite`.
- The config names the environment variable that holds the connection string; the string itself is not stored. Set the variable in the environment you run the tool in; the app started by the tool inherits it. Writing it into `config.json` is refused.
- The tool only reads. `resetDatabase` is your command; it runs before every start so that each run begins with the same data, and it is required.
- Use a database made for this, with made-up data. The reset command you write will delete it, and its rows end up in the committed recording.
- Generated GUID keys are stored as numbers per column (`<GUID Orders.Id#2>`), so a request that touches a different row than before is still seen.

### Services the app calls

List the HTTP services the app depends on and point the app at the tool's stand-ins. `record` asks each real service once and keeps its answers; after that, and in every `gate`, the stand-in answers and the real service is not contacted. The calls the app makes are compared too:

```text
=== notify
-outgoing: payments POST /charge authorization=present body={"amount":34}
+outgoing: payments POST /charge authorization=present body={"amount":35}
```

```json
"start": { "command": "dotnet", "args": ["run", "--project", "src/Web"],
           "environment": { "Payments__BaseUrl": "{standIn:payments}" } },
"standIns": [ { "name": "payments", "upstream": "https://sandbox.payments.example" } ]
```

- The app's address for the service must come from configuration; `{standIn:name}` is replaced by the stand-in's address.
- A call that was not recorded gets an error from the stand-in and fails the step.
- Every `record` asks the real services again. When their answers differ each time (a language model), two recordings of the same code differ too. `net-anything record --keep-answers` makes the recording again from the answers already in `.netanything/outgoing.json` and asks nobody: for a recording you repeat after changing a scrub rule, the config or a step that calls no service. It is refused when there is no earlier recording or when `outgoing.json` was edited since, and it fails when the app makes a call the file has no answer for; then record without the option. As in a gate, a call whose body changed gets the next stored answer for its address.
- The answers are stored in `.netanything/outgoing.json` as received, because they have to be replayed. `Authorization` and `Set-Cookie` headers are never stored, and the app's `Authorization` header is written only as present or absent. Everything else is: record against a sandbox or test account and read the file before you commit it.
- HTTP only.

`gate` checks that the recording was committed on the base branch (`origin/HEAD`, else `main`, else `master`); pass another with `--base <branch>`. Its first output line names the branch and commit it used, so a reviewer can see what the gate was anchored to. The commit in "Recording from commit" is the code the recording was made from: `HEAD` when `record` ran, which is the commit before the one that holds the recording.

### An app that writes to the user's profile

An app that keeps settings, logs or a database under the user's profile (`%APPDATA%`, `%LOCALAPPDATA%`) writes to your real profile during `record` and `gate`, and what it finds there differs from machine to machine. No option isolates it. Point it at a folder in the repository instead:

```json
"start": { "command": "dotnet", "args": ["run", "--project", "src/App", "--no-build"],
           "environment": {
             "USERPROFILE": "{repo}/.profile",
             "APPDATA": "{repo}/.profile/AppData/Roaming",
             "LOCALAPPDATA": "{repo}/.profile/AppData/Local" } }
```

- `{repo}` in an environment value is replaced by the folder of the checkout the tool runs in, so the value is also right in a clone elsewhere and in the copy `probe` makes. It works in the `environment` of `build`, `start`, `startAfter`, `resetDatabase`, a console step and a worker step's `run`.
- The folders must be there before the app starts: commit them with a placeholder file in each (`.profile/AppData/Roaming/.gitkeep`, `.profile/AppData/Local/.gitkeep`). For a folder that is missing, `Environment.GetFolderPath` returns an empty string on .NET 9 and the path on .NET 10, so the app writes somewhere else after the upgrade and the gate fails on that.
- Set all three variables. With `APPDATA` alone .NET still reports the real folder. `Environment.SpecialFolder.UserProfile`, Documents, Desktop, the registry and the Windows credential store are not redirected. Measured on Windows with .NET 9.0.23 and 10.0.15; the variables other systems use (`HOME`, `XDG_CONFIG_HOME`) were not tried.
- For a console program, a worker, a library or a desktop app, add `"files": [".profile/"]`: what the app writes there is then compared and put back. An HTTP app has no `files` (the config is refused with it): what it writes into the folder stays there after a run, so empty it yourself between runs.
- A path the app prints now holds the checkout's folder, which is another one on another machine. A scrub rule with `{repoPath}` in its pattern replaces it wherever the tool runs. Add it to `.netanything/scrub.json` before recording:

```json
[ { "why": "The app prints where its profile is.", "in": ["body"], "pattern": "{repoPath}", "replace": "<REPO>" } ]
```

`{repoPath}` matches the folder written with either kind of slash, or with doubled backslashes as in JSON (any number of them, as in JSON kept as a string inside JSON). It does not match a longer name that starts the same (`shop-old` next to `shop`). No rule is proposed for it; you write it. An app whose output depends on the length of that path (a field cut at a fixed width) still differs in another folder.

## What do my steps reach?

A gate compares only the steps you wrote. `net-anything coverage` lists what none of them reaches, so you can see it while you write `requests.json`, before you record:

```text
20 of 46 routes found in the source are reached by a step.
No step reaches:
  GET    /Admin/EditCatalogItem  src/Web/Pages/Admin/EditCatalogItem.cshtml
  POST   /Manage/ChangePassword  src/Web/Controllers/ManageController.cs:155
  POST   /User/Logout            src/Web/Controllers/UserController.cs:41
Steps that reach none of these routes (a static file, middleware, or a route the source does not show):
  09-static-image: GET /images/products/1.png
```

- For an HTTP app the routes are read from the C# source tracked by git; the app is not started. Found: `MapGet`, `MapPost`, `MapPut`, `MapDelete`, `MapPatch`, `MapMethods` and `MapHealthChecks` with a literal pattern (with the `MapGroup` prefixes the source shows; a route added to a builder that a method receives is shown with `...` and counts for any path that ends like it), controller actions with route attributes or under the default route `{controller=Home}/{action=Index}/{id?}`, Razor pages with their handlers, and Blazor components with `@page`. `--in <folder>` reads one project only.
- Not found: a route added by a library or in a loop, an action a controller inherits, a custom route convention. A route the source cannot place is named and not counted: a pattern held in a constant, or a pattern without a name of its own (`/`, `/{id}`) on a builder a method receives. Names are compared without case and hyphens, so `/order/my-orders` reaches `MyOrders`.
- For a library the public members come from its assembly and the calls are made once, as `record` makes them, because only then is it known which overload a step reaches. Counted: constructors, methods and static properties. Left out: abstract and generic methods, delegates, constructors and static members of generic types, what the compiler writes for a record or an automatic property, and instance properties, which are read whenever their object is a result. A library that calls other services needs its recording first: coverage answers from `outgoing.json` and never asks the real services.
- A console program, a worker and a desktop app have no such list; use `probe`.
- It only informs: no gate is affected. A step that reaches a route may still check little of what the route does, which is what `probe` measures.

## How strong is my gate?

A gate that passes says the recorded requests still get the same answers. It says nothing about code no request reaches. `coverage` shows the routes without a step; `net-anything probe` measures the rest: it plants small changes (a flipped comparison, `+` for `-`, a number off by one, a removed call) in a throwaway copy of the last commit, one at a time, and reports which ones the recording notices.

```text
caught   src/Web/Pages/Basket/BasketViewModel.cs:11  * → /
MISSED   src/Web/Configuration/RevokeAuthenticationEvents.cs:31  removed: context.RejectPrincipal();
Caught 3 of 12 planted changes.
```

Each `MISSED` line is behaviour nobody is checking. Add a request that reaches it and record again.

- Your working tree is not touched; the changes are made in a temporary clone of the last commit (`git clone --shared`, so `.git` is a folder there as in your checkout), which is removed afterwards. Files git does not track are not in it.
- `--max <n>` sets how many changes are tried (default 20; each one starts the app once). `--in <folder>` limits them to one project. The same code always gets the same changes.
- It only informs: the exit code is 0 and no gate is affected.
- When the unchanged copy does not pass the gate, `probe` prints the differences as `gate` does and stops: it can only tell caught from missed when the starting point passes. The copy is in another folder and holds tracked files only, so an app whose output depends on either differs there.
- The copy runs against the same test database and port as `gate`, so do not run them at the same time.

## On a pull request

This repository is also a GitHub Action that runs the gate and writes its result where a reviewer looks: a comment on the pull request (one comment, replaced by each run) and the job summary. The job fails when the gate fails.

```yaml
name: gate
on: pull_request

permissions:
  contents: read
  pull-requests: write

jobs:
  gate:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          fetch-depth: 0 # the gate reads history to check where the recording was committed
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: 10.0.x
      - uses: Esquetta/net-anything@v0.1.3
```

- The job must be able to run your app as `record` did: the same test database, environment variables and SDKs. A recording made on Windows of an app whose answers depend on the system belongs on a Windows runner.
- The recording is checked against the branch the pull request targets (`origin/<that branch>`); `base` names another.
- Other inputs: `working-directory`, `allow-unported`, `comment` (`false` leaves only the job summary), `version` (of the tool) and `install` (`false` when an earlier step installed the tool, for example from source). The output `result` is the gate's last line.
- A pull request from a fork gets a read-only token: the comment is skipped with a warning and the job summary still holds the result.
- The comment and the summary hold what the gate printed, and after a failure that includes the last lines the app wrote. GitHub hides secrets in the job log only, so an app that prints a secret puts it in the comment; set `comment: false` for such an app.

## With the upgrade skills of dotnet/skills

[dotnet/skills](https://github.com/dotnet/skills) holds Microsoft's skills for coding agents. Its `dotnet-upgrade` plugin tells the agent how to move a project from one .NET version to the next: which breaking changes to look for and how to resolve them. It ends with "run the tests and smoke-test the app". `net-anything` is that last step made strict: it does not change your code, it says whether the app still answers the same.

```text
/plugin marketplace add dotnet/skills
/plugin install dotnet-upgrade@dotnet-agent-skills
```

1. On the original code: `net-anything init`, complete the draft, `net-anything record`, and commit `.netanything/` by itself on the base branch.
2. On a branch: let the agent upgrade with the skill for your versions (`migrate-dotnet8-to-dotnet9`, then `migrate-dotnet9-to-dotnet10`).
3. `net-anything gate`. A difference is either a breaking change the skill's notes describe, to be fixed or accepted by a person, or a change nobody meant.

**One run, as an example.** eShopOnWeb, from .NET 8 to .NET 10, with SQL Server (LocalDB). A coding agent followed the two skills: the solution built on `net10.0` and its 44 unit tests passed. Then:

```text
$ net-anything gate
FAIL: The database 'catalog' could not be read (SqlException): Cannot open database "NetAnythingTrial.Catalog" ...
  | An error was generated for warning 'Microsoft.EntityFrameworkCore.Migrations.PendingModelChangesWarning':
  | The model for context 'CatalogContext' has pending changes.
```

The app started and answered, but no longer created its database. The skill lists this change as high impact and says how to resolve it; the agent had read it and left it as "could not tell". With the skill's workaround applied:

```text
$ net-anything gate
40/40 steps match; the starting data differs.
=== (start)
-database: identity.AspNetRoles + ConcurrencyStamp=NULL, Id=<GUID ...>, Name=Administrators, ...
+database: identity.AspNetRoles + ConcurrencyStamp=<GUID ...>, Id=<GUID ...>, Name=Administrators, ...
FAIL
```

Every page answered as before, and a seeded role is now stored differently. The skills do not mention that one. This was a single run on one app, and the agent was told not to start the app against a database, which the skill's own last step asks for; the details are in [docs/STATUS.md](https://github.com/Esquetta/net-anything/blob/main/docs/STATUS.md).

The skills know what changed between two versions and the gate does not; the gate sees what your app does and the skills do not. A behavioural change in the skill's list that none of your steps exercises still passes the gate, so read the list too.

## Limits

- A gate is only as strong as the requests you recorded. A change no request exercises passes; `coverage` lists the routes or public members without a step and `probe` shows how much of the code the steps check.
- The lock relies on git history and on a base branch the agent does not control. Rewriting history, moving the base branch, upgrading directly on the base branch, or passing a different `--base` defeats it.
- `record` trusts the environment it runs in. Environment variables that inject code into a .NET process are not checked.
- The code checks raise the cost of cheating; they do not rule it out. They read C# only, treat a string literal as a pasted answer when it holds a whole recorded line or a part of one that is more than a name, and know the xUnit, NUnit and MSTest attributes. A test whose body was emptied still counts as present. [docs/STATUS.md](https://github.com/Esquetta/net-anything/blob/main/docs/STATUS.md) lists the known gaps.
- Scrub rules hide what they replace: a changed claim inside a JWT or a changed cookie lifetime passes.
- Only scrubbed responses are stored, but read `recording.json` before you commit it: a secret no rule knows about would be in it.

## Licence

MIT

net-anything is an independent project. It is not affiliated with, endorsed or sponsored by Microsoft. Microsoft, .NET, ASP.NET, Visual Studio and Windows are trademarks of the Microsoft group of companies.
