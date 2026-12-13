# LogServer

![The EV charging test environment, the log server (Log) highlighted](docs/EVChargingTestEnvironment.svg)

The log server for charging stations as a [WWCP_Node](https://github.com/OpenChargingCloud/WWCP_Node):
it takes the log files charging stations upload - by HTTP PUT on a port of its
own, and over SFTP on the node's SSH server - keeps each of them with what is
known about how it came, and shows them in its web interface, its JSON API and
its command line.

It is run by [LogServerCLI](https://github.com/OpenChargingCloud/LogServerCLI),
whose README says how it is configured, how charging stations upload to it,
and what its web interface and JSON API offer.

| | |
|---|---|
| `LogServer/LogServerNode.cs` | the node: the `logServer` section, live runtime updates & `OnReload`, quotas & maintenance, the SFTP `/upload` dropbox (with `<station>/<file>` subfolders and session-isolated `.part` uploads) |
| `LogServer/LogServerNode.HTTPUploads.cs` | uploads by HTTP PUT (streamed to disk with incremental SHA-256, Basic Auth, anonymous or mTLS `clientRoot` client certificates) |
| `LogServer/UploadPortCertificate.cs` | the certificate of the upload port - its own, not the web interface's |
| `LogServer/LogServerNode.Uploaders.cs` | the accounts in the `uploader` role, per-uploader charging-station bindings (`uploader-stations.json`), temporary pause/enable, one-time password rotation and SSH public key management |
| `LogServer/Uploads/` | the store of the uploads (`UploadStore`) and archive/log inspection (`UploadInspector`: `.zip`, `.tar.gz`, `.tar`, `.gz`, bounded head/tail previews) |
| `LogServer/HTTPAPI/` | the JSON API below `/api/v1/logServer` (status, runtime settings, search, archive inspection/previews, bulk removal & `.zip` bundles, uploaders & SSH keys) |
| `LogServer/CommandLine/` | `logServer`, `uploads` (list, search, single/bulk remove) and `uploaders` |
| `LogServer/Frontend/` | the web interface: TypeScript and SCSS, bundled by webpack and embedded, with its unit & conformance tests (`npm test`) |
| `LogServerTests/` | unit & end-to-end tests (HTTP, mTLS, SFTP, quotas, archive inspection, runtime settings), and WWCP_Node's conformance suite |

```
dotnet test LogServerTests/LogServerTests.csproj
npm --prefix LogServer/Frontend test
```

Open Source under the **Affero GPL 3.0 license**. See the
[Contributor License Agreement](Contributor%20License%20Agreement.txt) and
[SECURITY.md](SECURITY.md).
