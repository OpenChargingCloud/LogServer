# Working on LogServer

LogServer is the log server for charging stations in C# on .NET 11: it takes
the log files they upload, by HTTP PUT and over SFTP, keeps them, and shows
them in a web interface, a JSON API and a command line. It is a library, a kind
of [WWCP_Node](https://github.com/OpenChargingCloud/WWCP_Node), and is started
by [LogServerCLI](https://github.com/OpenChargingCloud/LogServerCLI). Use
English for code, comments, documentation and commit messages.

## Find the right file

| Area | Where |
| --- | --- |
| Start, stop, reload, live settings, maintenance, uploads over SFTP | `LogServer/LogServerNode.cs` |
| The upload port: who uploads, for which station, writing the body | `LogServer/LogServerNode.HTTPUploads.cs` |
| Its certificate, which is not the web interface's | `LogServer/UploadPortCertificate.cs` |
| Uploaders: accounts, stations, pause, passwords, SSH keys | `LogServer/LogServerNode.Uploaders.cs` |
| The `logServer` section of the configuration, its keys and defaults | `LogServer/LogServerSettings.cs` |
| Resources and roles | `LogServer/LogServerAccess.cs` |
| Files and index on the disk, quotas, retention, queries | `LogServer/Uploads/UploadStore.cs` |
| Looking into archives and logs | `LogServer/Uploads/UploadInspector.cs` |
| The JSON API below `/api/v1/logServer` | `LogServer/HTTPAPI/LogServerHTTPAPI.cs` |
| The commands `logServer`, `uploads` and `uploaders` | `LogServer/CommandLine/` |
| The web interface | `LogServer/Frontend/` |
| Tests | `LogServerTests/`, and `*.test.ts` beside the pages |

The switches such as `--upload-port`, the systemd units and the user
documentation are in LogServerCLI. Accounts, certificates, SSH, the log and the
shared part of the web interface come from WWCP_Node, HTTP, TLS and SFTP from
[Hermod](https://github.com/Vanaheimr/Hermod). Fix a defect in them there, and
do not work around it here.

## Build and test

You need the .NET 11 SDK, Node 22 or newer, and the other repositories beside
this one, as they are referenced by relative path. The easiest way to have them
all, at versions that fit together, is LogServerCLI with its submodules, where
this repository is `libs/LogServer`:

```sh
git clone --recurse-submodules https://github.com/OpenChargingCloud/LogServerCLI.git
```

There is no solution file here. In this repository:

```sh
dotnet build LogServerTests/LogServerTests.csproj
dotnet test LogServerTests/LogServerTests.csproj --no-build
```

- The build runs `npm ci` and webpack when their inputs changed, the shared
  frontend of WWCP_Node among them, and embeds `Frontend/dist`. Without Node,
  `-p:SkipFrontendBuild=true` takes what is in `dist`, or builds without a web
  interface.
- The suite takes minutes. Run one test class with
  `--filter "FullyQualifiedName~UploadStoreTests"`.
- The build does not check the types of the frontend's tests and does not run
  them. In `LogServer/Frontend`:

  ```sh
  npm run typecheck
  npm run typecheck:test
  npm test
  ```

- This repository has no CI of its own. LogServerCLI builds and tests it on
  Windows and on Debian 13, at the commit it pins.

## Rules to keep

- **An upload is streamed to the disk**, hashed on the way, and never held in
  memory. Downloads and archives are streamed as well.
- **An upload refused or broken off leaves nothing behind**, and is not in the
  index. What a stopped log server left unfinished is taken away at the next
  start.
- **No file overwrites another.** The store gives each file a name of its own;
  what the station called it is in the index only.
- **Names from outside are hostile.** Whatever becomes part of a path goes
  through `UploadStore.SafePart`, and a station name through
  `IsValidChargingStationName`.
- **An uploader uploads for its own station**, unless it was granted others or
  any. Every way to upload asks `WhyMayNotUploadForStation`, and so must a new
  one.
- **What is unpacked is bounded.** An archive may be a bomb: keep the limits of
  `UploadInspector` on listed entries, previewed bytes and decompressed bytes.
- **The index stays readable.** `uploads.jsonl` is one JSON object a line,
  UTF-8 without a byte order mark. A line that cannot be read is reported and
  passed over; it does not stop the start.
- **Nothing is written beside the program**, which is read-only under systemd.
  Hermod's `HTTPAPI` logs there unless it is given a `LoggingPath`.
- **Passwords are shown once and never logged.** An upload URL may carry one,
  so it does not go into the log with it.
- **The upload port serves uploads and nothing else**, and with TLS switched on
  but no certificate to show it refuses rather than speak plain HTTP.

## What changes together

- **A setting**: its key, default, parsing and `ToJSON` in
  `LogServerSettings.cs`, and `KnownKeys`, or `PUT settings` refuses it. Say
  whether it holds at once or after a restart. Then `src/api/client.ts` and
  `src/pages/logServer.ts` of the frontend, and the README of LogServerCLI,
  with a switch there if it needs one.
- **A route**: its handler and the list in the comment of `LogServerHTTPAPI`,
  the permission it asks for, `src/api/client.ts`, and the README of
  LogServerCLI. A route such as `/uploads/archive` is beside `/uploads/{id}`:
  test that both are still reached.
- **A public member**: LogServerCLI builds on it.

## Write tests

- Add a test that fails without the change, and see it fail. For a new refusal,
  add a case that is still accepted.
- Take ports from `TestPorts.Free()` of the WWCP_Node test kit, listen on
  127.0.0.1, and put all files into a temporary directory. Never use the
  default port 8363.
- `LogServerConformance` asks of a log server what every node must answer. When
  one of its inherited tests fails, the log server is wrong, not the suite.
- Pages are tested against the stand-in of `Frontend/test/logServer.ts`. Import
  it before the page.

## Style

Follow the code around you: framework type names (`String`, `Int32`,
`Boolean`), parameters in PascalCase, aligned columns, block-scoped namespaces,
`#region` blocks and XML documentation on public members. New files start with
the AGPL header of the existing ones. A comment says why, not what.

The frontend is TypeScript and SCSS with lit-html, and no other framework.
TypeScript stays at 6, as 7 breaks ts-loader. The page has a strict
Content-Security-Policy: no `eval`, and no source map that needs it.

## Prepare the change

- Update [README.md](README.md) when a file or an area is added, and the README
  of LogServerCLI when the behaviour changes.
- Commit on `master`, not on the detached HEAD a submodule update leaves.
  LogServerCLI then needs a commit that moves its `libs/LogServer`: push this
  repository first.
- Commit and push only when asked to. Where the clone has several remotes, push
  to all of them.
- Vulnerabilities are reported privately. See [SECURITY.md](SECURITY.md).
- State which checks you ran and which you left out.
