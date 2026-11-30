# net-anything

Record how an app behaves, let your coding agent upgrade it, and gate on identical behaviour. For .NET.

Upgrade tooling stops at "it builds and the tests pass". `net-anything` records what the running app answered before the upgrade and refuses the upgrade until it answers the same way afterwards. It is a tool your agent drives; it never calls a model itself.

Status: early. One slice works end to end (HTTP responses of one ASP.NET Core app). See [docs/STATUS.md](docs/STATUS.md) for what is verified and what is not.

## How it works

1. Describe how to start the app and which requests to send, in `.netanything/`.
2. `net-anything record` on the original code. It starts the app twice, replays the requests, and explains the differences between the two runs (tokens, GUIDs, clocks) with scrub rules that each carry a reason. If two runs of the unchanged app still differ, nothing is recorded.
3. Commit `.netanything/` by itself.
4. Upgrade the app on a branch.
5. `net-anything gate`. Exit code 0 only if every recorded step still gets the same status, headers, cookies and body. Otherwise you get the differing lines per step.

```text
38/40 steps match.
=== 32-order-detail-missing
-status: 400
+status: 404
FAIL
```

## What the gate refuses

- A recording, request list, config or scrub rule edited after recording.
- A recording made again on the changed app.
- A recording committed together with app changes.
- A step that could not run, or an app that does not start. That is a failure, not a skip.

Server errors are compared by exception type, not by message.

`net-anything selftest` proves this on your machine: it records a built-in fixture app and requires the gate to pass the unchanged app and refuse eleven planted faults and tampering attempts.

## Setup

Requires the .NET 10 SDK and git.

```text
dotnet pack src/NetAnything -o ./artifacts
dotnet tool install --global --add-source ./artifacts net-anything
net-anything selftest
```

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
  { "id": "receipt", "method": "GET", "path": "/receipts/{{orderRef}}" }
]
```

`gate` checks that the recording comes from a commit on the base branch (`origin/HEAD`, else `main`, else `master`); pass another with `--base <branch>`.

## Limits

- A gate is only as strong as the requests you recorded. A change no request exercises passes.
- The lock relies on git history. An agent that rewrites history or moves the base branch can defeat it.
- Only scrubbed responses are stored, but read `recording.json` before you commit it: a secret no rule knows about would be in it.

## Licence

MIT
