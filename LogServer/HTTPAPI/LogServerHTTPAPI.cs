/*
 * Copyright (c) 2026-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of LogServer <https://github.com/OpenChargingCloud/LogServer>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Globalization;
using System.IO.Compression;
using System.Diagnostics.CodeAnalysis;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.Node.Web;
using cloud.charging.open.protocols.WWCP.Node.Logging;

#endregion

namespace cloud.charging.open.LogServer
{

    /// <summary>
    /// The JSON API of a log server: what every node's has, and the log server
    /// at "/api/v1/logServer".
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item>GET  /api/v1/logServer                          - how the log server stands: where uploads are taken, how many are kept.</item>
    ///   <item>GET  /api/v1/logServer/settings                 - the "logServer" section as it is in effect, the switches of this start included.</item>
    ///   <item>PUT  /api/v1/logServer/settings                 - merge fields into the "logServer" section and apply live runtime settings.</item>
    ///   <item>GET  /api/v1/logServer/uploads                  - the uploads, filtered by ?uploader=, ?chargingStation=, ?search=, ?since=, ?until=, ordered by ?order=newest|oldest, paged by ?skip= and ?take=.</item>
    ///   <item>GET  /api/v1/logServer/uploads/archive          - download selected uploads (?ids=1,2,3) bundled as one .zip stream.</item>
    ///   <item>POST /api/v1/logServer/uploads/remove           - bulk-remove uploads by { "ids" } or { "chargingStation"?, "olderThanDays"? }.</item>
    ///   <item>GET  /api/v1/logServer/uploads/{id}             - one upload.</item>
    ///   <item>GET  /api/v1/logServer/uploads/{id}/file        - its file streamed from the disk, to save - or, with ?inline=true, as text.</item>
    ///   <item>GET  /api/v1/logServer/uploads/{id}/inspect     - its kind (.zip, .tar.gz, .tar, .gz, text, binary) and, for an archive, its entries.</item>
    ///   <item>GET  /api/v1/logServer/uploads/{id}/preview     - a bounded head or tail UTF-8 preview (?entry=, ?mode=head|tail, ?maxBytes=).</item>
    ///   <item>GET  /api/v1/logServer/uploads/{id}/entry       - one file extracted from an archive (?path=, ?inline=true).</item>
    ///   <item>POST /api/v1/logServer/uploads/{id}/remove      - the upload and its file taken away.</item>
    ///   <item>GET  /api/v1/logServer/uploaders                - the accounts in the uploader role (with their station bindings and authorized SSH public keys).</item>
    ///   <item>POST /api/v1/logServer/uploaders                - { "id", "name"?, "sshKey"?, "anyStation"?, "allowedStations"? }: an uploader more, answered with its password, once.</item>
    ///   <item>POST /api/v1/logServer/uploaders/stations       - { "id", "anyStation"?, "allowedStations"? }: configure which charging stations an uploader may upload for.</item>
    ///   <item>POST /api/v1/logServer/uploaders/disable        - { "id" }: temporarily pause an uploader without revoking its credentials or station binding.</item>
    ///   <item>POST /api/v1/logServer/uploaders/enable         - { "id" }: re-enable a paused uploader.</item>
    ///   <item>POST /api/v1/logServer/uploaders/password       - { "id" }: a new password for an uploader, answered once.</item>
    ///   <item>POST /api/v1/logServer/uploaders/sshKeys        - { "id", "key", "label"? }: authorize an SSH public key for SFTP uploads.</item>
    ///   <item>POST /api/v1/logServer/uploaders/sshKeys/remove - { "id", "fingerprint" }: revoke an uploader's SSH public key.</item>
    ///   <item>POST /api/v1/logServer/uploaders/remove         - { "id" }: an uploader no longer let upload.</item>
    /// </list>
    /// </remarks>
    public class LogServerHTTPAPI : NodeHTTPAPI
    {

        #region Properties

        /// <summary>
        /// The log server this API speaks for.
        /// </summary>
        public LogServerNode  LogServer  { get; }

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Create and register the JSON API within the given HTTP server.
        /// </summary>
        public LogServerHTTPAPI(HTTPServer     HTTPServer,
                                LogServerNode  Node,
                                HTTPExtAPI     ExtAPI,
                                EventLog       Log,
                                HTTPPath?      APIPath   = null,
                                String?        Version   = null)

            : base(HTTPServer,
                   Node,
                   ExtAPI,
                   Log,
                   APIPath,
                   Version ?? typeof(LogServerHTTPAPI).Assembly.GetName().Version?.ToString(3) ?? "0.0.0")

        {

            this.LogServer = Node;

            var root = HTTPPath.Root + "v1/logServer";

            AddHandler(root,                                  GetStatus,                 HTTPMethod.GET);
            AddHandler(root + "/settings",                    GetSettings,               HTTPMethod.GET);
            AddHandler(root + "/settings",                    PutSettings,               HTTPMethod.PUT);
            AddHandler(root + "/uploads",                     GetUploads,                HTTPMethod.GET);
            AddHandler(root + "/uploads/archive",             GetUploadsArchive,         HTTPMethod.GET);
            AddHandler(root + "/uploads/remove",              PostRemoveUploads,         HTTPMethod.POST);
            AddHandler(root + "/uploads/{id}",                GetUpload,                 HTTPMethod.GET);
            AddHandler(root + "/uploads/{id}/file",           GetUploadFile,             HTTPMethod.GET);
            AddHandler(root + "/uploads/{id}/file",           GetUploadFile,             HTTPMethod.HEAD);
            AddHandler(root + "/uploads/{id}/inspect",        GetInspectUpload,          HTTPMethod.GET);
            AddHandler(root + "/uploads/{id}/preview",        GetPreviewUpload,          HTTPMethod.GET);
            AddHandler(root + "/uploads/{id}/entry",          GetArchiveEntry,           HTTPMethod.GET);
            AddHandler(root + "/uploads/{id}/remove",         PostRemoveUpload,          HTTPMethod.POST);
            AddHandler(root + "/uploaders",                   GetUploaders,              HTTPMethod.GET);
            AddHandler(root + "/uploaders",                   PostUploader,              HTTPMethod.POST);
            AddHandler(root + "/uploaders/stations",          PostUploaderStations,      HTTPMethod.POST);
            AddHandler(root + "/uploaders/disable",           PostDisableUploader,       HTTPMethod.POST);
            AddHandler(root + "/uploaders/enable",            PostEnableUploader,        HTTPMethod.POST);
            AddHandler(root + "/uploaders/password",          PostPassword,              HTTPMethod.POST);
            AddHandler(root + "/uploaders/sshKeys",           PostUploaderSSHKey,        HTTPMethod.POST);
            AddHandler(root + "/uploaders/sshKeys/remove",    PostRemoveUploaderSSHKey,  HTTPMethod.POST);
            AddHandler(root + "/uploaders/remove",            PostRemoveUploader,        HTTPMethod.POST);

            // Every browser on the Uploads page hears of an upload at once.
            Node.Uploads.OnUploaded += upload => Publish("upload",        upload.ToJSON());
            Node.Uploads.OnRemoved  += upload => Publish("uploadRemoved", new JObject(new JProperty("id", upload.Id)));

        }

        #endregion


        #region (private) GetStatus(Request) / GetSettings(Request)

        private Task<HTTPResponse> GetStatus(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LogServerAccess.Uploads), false, out _, out var refused))
                return Task.FromResult(refused);

            return Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, LogServer.StatusJSON()));

        }

        private Task<HTTPResponse> GetSettings(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LogServerAccess.Uploads), false, out _, out var refused))
                return Task.FromResult(refused);

            return Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, LogServer.Settings.ToJSON()));

        }

        private async Task<HTTPResponse> PutSettings(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Edit(NodeResources.Configuration), true, out var user, out var refused))
                return refused;

            if (!TryParseJSONObject(Request, out var json, out var badRequest))
                return badRequest;

            var changed = await LogServer.TryUpdateSettings(json, user.Id.ToString());

            return changed.Outcome switch {

                       LogServerSettingsChangeOutcome.Changed   => JSONResponse(Request, HTTPStatusCode.OK, new JObject(
                                                                       new JProperty("said",                  changed.Said),
                                                                       new JProperty("settings",              LogServer.Settings.ToJSON()),
                                                                       new JProperty("configured",            LogServer.ConfiguredSettings.ToJSON()),
                                                                       new JProperty("status",                LogServer.StatusJSON()),
                                                                       new JProperty("waitingForRestart",     new JArray(changed.WaitingForRestart)),
                                                                       new JProperty("overriddenBySwitches",  new JArray(changed.OverriddenByCommandLine))
                                                                   )),

                       LogServerSettingsChangeOutcome.NotSaved  => ErrorJSON(Request, HTTPStatusCode.InternalServerError, changed.Said),
                       _                                        => ErrorJSON(Request, HTTPStatusCode.BadRequest,          changed.Said)

                   };

        }

        #endregion

        #region (private) GetUploads(Request)

        /// <summary>
        /// The uploads asked for, how many there are in all, and every uploader
        /// and charging station there is - for the filters to offer.
        /// </summary>
        private Task<HTTPResponse> GetUploads(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LogServerAccess.Uploads), false, out _, out var refused))
                return Task.FromResult(refused);

            var query = Request.QueryString;

            DateTimeOffset? since = null;
            DateTimeOffset? until = null;

            if (query.GetString("since") is { Length: > 0 } sinceText)
            {
                if (!DateTimeOffset.TryParse(sinceText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                    return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, $"'since' is no point in time: '{sinceText}'."));
                since = parsed;
            }

            if (query.GetString("until") is { Length: > 0 } untilText)
            {
                if (!DateTimeOffset.TryParse(untilText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                    return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, $"'until' is no point in time: '{untilText}'."));
                until = parsed;
            }

            var order = query.GetString("order") ?? "newest";

            if (order is not ("newest" or "oldest"))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, $"'order' is \"newest\" or \"oldest\", not '{order}'."));

            var uploads = LogServer.Uploads.Query(new UploadQuery(
                                                      Uploader:         query.GetString("uploader"),
                                                      ChargingStation:  query.GetString("chargingStation"),
                                                      Search:           query.GetString("search"),
                                                      Since:            since,
                                                      Until:            until,
                                                      Newest:           order == "newest",
                                                      Skip:             Math.Max(0, query.GetInt32("skip") ?? 0),
                                                      Take:             Math.Clamp(query.GetInt32("take") ?? UploadStore.DefaultPageSize, 1, UploadStore.MaxPageSize)
                                                  ),
                                                  out var total);

            return Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, new JObject(
                       new JProperty("total",             total),
                       new JProperty("uploads",           new JArray(uploads.Select(upload => upload.ToJSON()))),
                       new JProperty("uploaders",         new JArray(LogServer.Uploads.Uploaders.       Select(one => one.Name))),
                       new JProperty("chargingStations",  new JArray(LogServer.Uploads.ChargingStations.Select(one => one.Name)))
                   )));

        }

        #endregion

        #region (private) GetUpload(Request)

        private Task<HTTPResponse> GetUpload(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LogServerAccess.Uploads), false, out _, out var refused))
                return Task.FromResult(refused);

            if (!TryGetUpload(Request, out var upload, out var notFound))
                return Task.FromResult(notFound);

            return Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, upload.ToJSON()));

        }

        #endregion

        #region (private) GetUploadFile(Request)

        /// <summary>
        /// The file of an upload streamed directly from the disk - never held
        /// whole in memory, so files beyond 2 GiB download just as they were
        /// uploaded - to be saved under the name it came as, or with
        /// ?inline=true to be read in the browser as plain text.
        /// </summary>
        private Task<HTTPResponse> GetUploadFile(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LogServerAccess.Uploads), false, out _, out var refused))
                return Task.FromResult(refused);

            if (!TryGetUploadFile(Request, out var upload, out var file, out var failed))
                return Task.FromResult(failed);

            var length  = new FileInfo(file).Length;
            var inline  = String.Equals(Request.QueryString.GetString("inline"), "true", StringComparison.OrdinalIgnoreCase);

            Stream? stream = null;

            if (Request.HTTPMethod != HTTPMethod.HEAD && length > 0)
            {
                stream = new AutoClosingReadStream(
                             new FileStream(file,
                                            FileMode.Open,
                                            FileAccess.Read,
                                            FileShare.Read | FileShare.Delete,
                                            80 * 1024,
                                            FileOptions.Asynchronous | FileOptions.SequentialScan)
                         );
            }

            return Task.FromResult(BuildFileResponse(Request, upload.FileName, length, inline, stream));

        }

        #endregion

        #region (private) GetInspectUpload(Request) / GetPreviewUpload(Request) / GetArchiveEntry(Request)

        private Task<HTTPResponse> GetInspectUpload(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LogServerAccess.Uploads), false, out _, out var refused))
                return Task.FromResult(refused);

            if (!TryGetUploadFile(Request, out var upload, out var file, out var failed))
                return Task.FromResult(failed);

            try
            {
                var inspection = UploadInspector.Inspect(file, upload.FileName);
                return Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, inspection.ToJSON(upload)));
            }
            catch (Exception problem)
            {
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, $"'{upload.FileName}' could not be inspected: {problem.Message}"));
            }

        }

        private Task<HTTPResponse> GetPreviewUpload(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LogServerAccess.Uploads), false, out _, out var refused))
                return Task.FromResult(refused);

            if (!TryGetUploadFile(Request, out var upload, out var file, out var failed))
                return Task.FromResult(failed);

            var query     = Request.QueryString;
            var entry     = query.GetString("entry");
            var mode      = query.GetString("mode") ?? "head";

            if (mode is not ("head" or "tail"))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, $"'mode' is \"head\" or \"tail\", not '{mode}'."));

            var maxBytes  = Math.Clamp(query.GetInt32("maxBytes") ?? UploadInspector.DefaultPreviewBytes,
                                       UploadInspector.MinPreviewBytes,
                                       UploadInspector.MaxPreviewBytes);

            try
            {
                var preview = UploadInspector.Preview(file,
                                                      upload.FileName,
                                                      EntryPath:  entry,
                                                      Tail:       mode == "tail",
                                                      MaxBytes:   maxBytes);

                return Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, preview.ToJSON(upload.Id)));
            }
            catch (FileNotFoundException notThere)
            {
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.NotFound, notThere.Message));
            }
            catch (ArgumentException badArgument)
            {
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, badArgument.Message));
            }
            catch (Exception problem)
            {
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, $"'{upload.FileName}' could not be previewed: {problem.Message}"));
            }

        }

        private Task<HTTPResponse> GetArchiveEntry(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LogServerAccess.Uploads), false, out _, out var refused))
                return Task.FromResult(refused);

            if (!TryGetUploadFile(Request, out var upload, out var file, out var failed))
                return Task.FromResult(failed);

            var entryPath = Request.QueryString.GetString("path");

            if (String.IsNullOrWhiteSpace(entryPath))
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, "'path' is missing: name the archive entry to download."));

            var inline = String.Equals(Request.QueryString.GetString("inline"), "true", StringComparison.OrdinalIgnoreCase);

            try
            {

                var extracted = UploadInspector.OpenArchiveEntry(file,
                                                                 upload.FileName,
                                                                 entryPath,
                                                                 out var entryFileName,
                                                                 out var length);

                Stream? stream = null;

                if (length > 0)
                    stream = new AutoClosingReadStream(extracted);
                else
                    extracted.Dispose();

                return Task.FromResult(BuildFileResponse(Request, entryFileName, length, inline, stream));

            }
            catch (FileNotFoundException notThere)
            {
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.NotFound, notThere.Message));
            }
            catch (ArgumentException badArgument)
            {
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, badArgument.Message));
            }
            catch (Exception problem)
            {
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, $"'{entryPath}' could not be read from '{upload.FileName}': {problem.Message}"));
            }

        }

        private static HTTPResponse BuildFileResponse(HTTPRequest  Request,
                                                      String       FileName,
                                                      Int64        Length,
                                                      Boolean      Inline,
                                                      Stream?      Stream)
        {

            var ascii    = new String(FileName.Select(c => c is >= ' ' and < (Char) 127 and not '"' and not '\\' ? c : '_').ToArray());
            var builder  = new HTTPResponse.Builder(Request) {
                               HTTPStatusCode  = HTTPStatusCode.OK,
                               ContentType     = Inline
                                                     ? HTTPContentType.Text.PLAIN
                                                     : HTTPContentType.Application.OCTETSTREAM,
                               ContentLength   = (UInt64) Length,
                               CacheControl    = "no-store"
                           };

            if (Stream is not null)
                builder.ContentStream = Stream;
            else if (Request.HTTPMethod != HTTPMethod.HEAD)
                builder.Content = [];

            return builder.
                       Set("Content-Disposition",     $"{(Inline ? "inline" : "attachment")}; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(FileName)}").
                       Set("X-Content-Type-Options",  "nosniff").
                       Set("Content-Security-Policy", "default-src 'none'; sandbox").
                       AsImmutable;

        }

        #endregion

        #region (private) PostRemoveUpload(Request) / PostRemoveUploads(Request) / GetUploadsArchive(Request)

        private const Int32 MaxArchiveUploads = 200;

        private Task<HTTPResponse> PostRemoveUpload(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Edit(LogServerAccess.Uploads), true, out var user, out var refused))
                return Task.FromResult(refused);

            if (!TryGetUpload(Request, out var upload, out var notFound))
                return Task.FromResult(notFound);

            if (!LogServer.Uploads.Remove(upload.Id, out var removed, out var error) || removed is null)
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.NotFound, $"There is no upload {upload.Id}."));

            if (error is not null)
                return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.InternalServerError, $"Nothing was removed, since it could not be saved: {error}"));

            Log.Notice($"'{user.Id}' removed upload {removed.Id}: '{removed.FileName}' of '{removed.ChargingStation}', uploaded by '{removed.Uploader}' at {removed.Timestamp:u}.",
                       "logserver", "uploads");

            return Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, new JObject(
                       new JProperty("said", $"Upload {removed.Id} - '{removed.FileName}' of '{removed.ChargingStation}' - was removed, and its file with it.")
                   )));

        }

        private Task<HTTPResponse> PostRemoveUploads(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Edit(LogServerAccess.Uploads), true, out var user, out var refused))
                return Task.FromResult(refused);

            if (!TryParseJSONObject(Request, out var json, out var badRequest))
                return Task.FromResult(badRequest);

            IReadOnlyList<UploadEvent> removed;
            String? error;

            if (json["ids"] is JToken idsToken && idsToken.Type != JTokenType.Null)
            {

                if (idsToken is not JArray idsArray || idsArray.Count == 0)
                    return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, "\"ids\" must be a non-empty array of upload numbers."));

                var ids = new List<UInt64>(idsArray.Count);

                foreach (var item in idsArray)
                {
                    if (item.Type != JTokenType.Integer || item.Value<Int64>() < 1)
                        return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, $"'{item}' in \"ids\" is no upload number."));
                    ids.Add((UInt64) item.Value<Int64>());
                }

                if (!LogServer.Uploads.RemoveMany(ids, out removed, out error))
                    return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.InternalServerError, $"Nothing was removed, since it could not be saved: {error}"));

            }
            else
            {

                if (!TryText(json, "chargingStation", false, out var station, out var problem))
                    return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, problem));

                Int32? olderThanDays = null;

                if (json["olderThanDays"] is JToken daysToken && daysToken.Type != JTokenType.Null)
                {
                    if (daysToken.Type != JTokenType.Integer || daysToken.Value<Int64>() is < 1 or > LogServerSettings.LongestRetentionDays)
                        return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, $"\"olderThanDays\" must be a whole number of days between 1 and {LogServerSettings.LongestRetentionDays}."));
                    olderThanDays = daysToken.Value<Int32>();
                }

                if (station is null && olderThanDays is null)
                    return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.BadRequest, "Give \"ids\", \"chargingStation\" or \"olderThanDays\" to choose which uploads to remove."));

                var cutoff = olderThanDays is Int32 days
                                 ? LogServer.TimeProvider.GetUtcNow() - TimeSpan.FromDays(days)
                                 : (DateTimeOffset?) null;

                if (!LogServer.Uploads.RemoveWhere(upload =>
                                                       (station is null || String.Equals(upload.ChargingStation, station, StringComparison.OrdinalIgnoreCase)) &&
                                                       (cutoff  is null || upload.Timestamp < cutoff.Value),
                                                   out removed,
                                                   out error))
                {
                    return Task.FromResult(ErrorJSON(Request, HTTPStatusCode.InternalServerError, $"Nothing was removed, since it could not be saved: {error}"));
                }

            }

            var freedBytes = removed.Sum(one => one.Size);

            if (removed.Count > 0)
                Log.Notice($"'{user.Id}' removed {removed.Count} upload(s) ({LogServerNode.SizeOf(freedBytes)}).", "logserver", "uploads");

            var said = removed.Count == 0
                           ? "No matching uploads were found."
                           : $"{removed.Count} upload(s) ({LogServerNode.SizeOf(freedBytes)}) were removed, and their files with them.";

            return Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, new JObject(
                       new JProperty("removed",     removed.Count),
                       new JProperty("freedBytes",  freedBytes),
                       new JProperty("ids",         new JArray(removed.Select(one => one.Id))),
                       new JProperty("said",        said)
                   )));

        }

        private async Task<HTTPResponse> GetUploadsArchive(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LogServerAccess.Uploads), false, out _, out var refused))
                return refused;

            var idsText = Request.QueryString.GetString("ids");

            if (String.IsNullOrWhiteSpace(idsText))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, "'ids' is missing: pass comma-separated upload numbers, e.g. ?ids=1,2,3.");

            var parts = idsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (parts.Length == 0 || parts.Length > MaxArchiveUploads)
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, $"An archive bundles between 1 and {MaxArchiveUploads} uploads at a time.");

            var items = new List<(UploadEvent Upload, String FilePath)>(parts.Length);
            var seen  = new HashSet<UInt64>();

            foreach (var part in parts)
            {

                if (!UInt64.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id < 1)
                    return ErrorJSON(Request, HTTPStatusCode.BadRequest, $"'{part}' is no upload number.");

                if (!seen.Add(id))
                    continue;

                if (!LogServer.Uploads.TryGet(id, out var upload) || upload is null)
                    return ErrorJSON(Request, HTTPStatusCode.NotFound, $"There is no upload {id}.");

                var filePath = LogServer.Uploads.FileOf(upload);

                if (!File.Exists(filePath))
                    return ErrorJSON(Request, HTTPStatusCode.Gone, $"The file of upload {id} is no longer on the disk.");

                items.Add((upload, filePath));

            }

            var tempZip = new FileStream(Path.Combine(Path.GetTempPath(), $"logserver-archive-{Guid.NewGuid():N}.zip"),
                                         FileMode.CreateNew,
                                         FileAccess.ReadWrite,
                                         FileShare.None,
                                         80 * 1024,
                                         FileOptions.DeleteOnClose | FileOptions.Asynchronous);

            try
            {

                using (var archive = new ZipArchive(tempZip, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var (upload, filePath) in items)
                    {

                        var lower  = upload.FileName.ToLowerInvariant();
                        var level  = lower.EndsWith(".zip", StringComparison.Ordinal) ||
                                     lower.EndsWith(".gz",  StringComparison.Ordinal) ||
                                     lower.EndsWith(".tgz", StringComparison.Ordinal) ||
                                     lower.EndsWith(".xz",  StringComparison.Ordinal) ||
                                     lower.EndsWith(".bz2", StringComparison.Ordinal) ||
                                     lower.EndsWith(".zst", StringComparison.Ordinal)
                                         ? CompressionLevel.NoCompression
                                         : CompressionLevel.Fastest;

                        var entryName  = $"{UploadStore.SafePart(upload.ChargingStation)}/{upload.Id}_{UploadStore.SafePart(upload.FileName)}";
                        var entry      = archive.CreateEntry(entryName, level);
                        entry.LastWriteTime = upload.Timestamp;

                        await using var source      = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 80 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await using var destination = entry.Open();
                        await source.CopyToAsync(destination, Request.CancellationToken);

                    }
                }

                var length = tempZip.Length;
                tempZip.Position = 0;

                var archiveName = $"uploads-{LogServer.TimeProvider.GetUtcNow().ToUniversalTime():yyyyMMdd-HHmmss}Z.zip";

                return BuildFileResponse(Request, archiveName, length, Inline: false, new AutoClosingReadStream(tempZip));

            }
            catch
            {
                await tempZip.DisposeAsync();
                throw;
            }

        }

        #endregion


        #region (private) GetUploaders(Request)

        private Task<HTTPResponse> GetUploaders(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LogServerAccess.Uploaders), false, out _, out var refused))
                return Task.FromResult(refused);

            return Task.FromResult(JSONResponse(Request, HTTPStatusCode.OK, LogServer.UploadersJSON()));

        }

        #endregion

        #region (private) PostUploader(Request) / PostUploaderStations(Request)

        private async Task<HTTPResponse> PostUploader(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Edit(LogServerAccess.Uploaders), true, out var user, out var refused))
                return refused;

            if (!TryParseJSONObject(Request, out var json, out var badRequest))
                return badRequest;

            if (!TryText(json, "id",     true,  out var id,     out var problem) ||
                !TryText(json, "name",   false, out var name,   out problem)     ||
                !TryText(json, "sshKey", false, out var sshKey, out problem)     ||
                !TryStationScope(json, out var anyStation, out var allowedStations, out problem))
            {
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, problem);
            }

            return Answer(Request, await LogServer.AddUploader(id!, name, user.Id.ToString(), sshKey, user.Id, anyStation, allowedStations));

        }

        private async Task<HTTPResponse> PostUploaderStations(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Edit(LogServerAccess.Uploaders), true, out var user, out var refused))
                return refused;

            if (!TryParseJSONObject(Request, out var json, out var badRequest))
                return badRequest;

            if (!TryText(json, "id", true, out var id, out var problem) ||
                !TryStationScope(json, out var anyStation, out var allowedStations, out problem))
            {
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, problem);
            }

            return Answer(Request, await LogServer.SetUploaderStations(id!, anyStation, allowedStations, user.Id.ToString()));

        }

        private static Boolean TryStationScope(JObject                           JSON,
                                               out Boolean                       AnyStation,
                                               out IReadOnlyList<String>?        AllowedStations,
                                               [NotNullWhen(false)] out String?  Problem)
        {

            AnyStation       = false;
            AllowedStations  = null;
            Problem          = null;

            if (JSON["anyStation"] is JToken anyToken && anyToken.Type != JTokenType.Null)
            {
                if (anyToken.Type != JTokenType.Boolean)
                {
                    Problem = "\"anyStation\" must be true or false.";
                    return false;
                }
                AnyStation = anyToken.Value<Boolean>();
            }

            if (JSON["allowedStations"] is JToken stationsToken && stationsToken.Type != JTokenType.Null)
            {

                if (stationsToken is not JArray stationsArray)
                {
                    Problem = "\"allowedStations\" must be an array of charging station names.";
                    return false;
                }

                var list = new List<String>(stationsArray.Count);

                foreach (var item in stationsArray)
                {
                    if (item.Type != JTokenType.String)
                    {
                        Problem = "\"allowedStations\" must be an array of charging station names.";
                        return false;
                    }
                    list.Add(item.Value<String>()!);
                }

                AllowedStations = list;

            }

            if (AnyStation && AllowedStations is { Count: > 0 })
            {
                Problem = "Give either \"anyStation\": true or \"allowedStations\", not both.";
                return false;
            }

            return true;

        }

        #endregion

        #region (private) PostUploaderSSHKey(Request) / PostRemoveUploaderSSHKey(Request)

        private async Task<HTTPResponse> PostUploaderSSHKey(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Edit(LogServerAccess.Uploaders), true, out var user, out var refused))
                return refused;

            if (!TryParseJSONObject(Request, out var json, out var badRequest))
                return badRequest;

            if (!TryText(json, "id",    true,  out var id,    out var problem) ||
                !TryText(json, "key",   true,  out var key,   out problem)     ||
                !TryText(json, "label", false, out var label, out problem))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, problem);

            return Answer(Request, await LogServer.AddUploaderSSHKey(id!, key!, label, user.Id.ToString(), user.Id));

        }

        private async Task<HTTPResponse> PostRemoveUploaderSSHKey(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Edit(LogServerAccess.Uploaders), true, out var user, out var refused))
                return refused;

            if (!TryParseJSONObject(Request, out var json, out var badRequest))
                return badRequest;

            if (!TryText(json, "id",          true, out var id,          out var problem) ||
                !TryText(json, "fingerprint", true, out var fingerprint, out problem))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, problem);

            return Answer(Request, await LogServer.RemoveUploaderSSHKey(id!, fingerprint!, user.Id.ToString(), user.Id));

        }

        #endregion

        #region (private) PostPassword(Request) / PostDisableUploader(Request) / PostEnableUploader(Request)

        private async Task<HTTPResponse> PostPassword(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Edit(LogServerAccess.Uploaders), true, out var user, out var refused))
                return refused;

            if (!TryParseJSONObject(Request, out var json, out var badRequest))
                return badRequest;

            if (!TryText(json, "id", true, out var id, out var problem))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, problem);

            return Answer(Request, await LogServer.NewUploaderPassword(id!, user.Id.ToString()));

        }

        private Task<HTTPResponse> PostDisableUploader(HTTPRequest Request)
            => PostUploaderDisabled(Request, Disabled: true);

        private Task<HTTPResponse> PostEnableUploader(HTTPRequest Request)
            => PostUploaderDisabled(Request, Disabled: false);

        private async Task<HTTPResponse> PostUploaderDisabled(HTTPRequest  Request,
                                                              Boolean      Disabled)
        {

            if (!TryAuthorize(Request, Permission.Edit(LogServerAccess.Uploaders), true, out var user, out var refused))
                return refused;

            if (!TryParseJSONObject(Request, out var json, out var badRequest))
                return badRequest;

            if (!TryText(json, "id", true, out var id, out var problem))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, problem);

            return Answer(Request, await LogServer.SetUploaderDisabled(id!, Disabled, user.Id.ToString(), user.Id));

        }

        #endregion

        #region (private) PostRemoveUploader(Request)

        private async Task<HTTPResponse> PostRemoveUploader(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Edit(LogServerAccess.Uploaders), true, out var user, out var refused))
                return refused;

            if (!TryParseJSONObject(Request, out var json, out var badRequest))
                return badRequest;

            if (!TryText(json, "id", true, out var id, out var problem))
                return ErrorJSON(Request, HTTPStatusCode.BadRequest, problem);

            return Answer(Request, await LogServer.RemoveUploader(id!, user.Id.ToString()));

        }

        #endregion


        #region (private) Answer(Request, Change)

        /// <summary>
        /// What a change of the uploaders came to: what it said, the password
        /// where one was made, and the uploaders as they are now - or why
        /// nothing changed, with the status that says whose fault.
        /// </summary>
        private HTTPResponse Answer(HTTPRequest     Request,
                                    UploaderChange  Change)

            => Change.Outcome switch {

                   UploaderChangeOutcome.Changed   => JSONResponse(Request, HTTPStatusCode.OK, new JObject(
                                                          new JProperty("said",       Change.Said),
                                                          new JProperty("uploader",   Change.Uploader),
                                                          new JProperty("password",   Change.Password),
                                                          new JProperty("uploaders",  LogServer.UploadersJSON())
                                                      )),

                   UploaderChangeOutcome.NotFound  => ErrorJSON(Request, HTTPStatusCode.NotFound,            Change.Said),
                   UploaderChangeOutcome.NotSaved  => ErrorJSON(Request, HTTPStatusCode.InternalServerError, Change.Said),
                   _                               => ErrorJSON(Request, HTTPStatusCode.BadRequest,          Change.Said)

               };

        #endregion

        #region (private) TryGetUpload / TryGetUploadFile

        private Boolean TryGetUpload(HTTPRequest                             Request,
                                     [NotNullWhen(true)]  out UploadEvent?   Upload,
                                     [NotNullWhen(false)] out HTTPResponse?  NotFound)
        {

            Upload    = null;
            NotFound  = null;

            var text  = Request.ParsedURLParameters.Length > 0
                            ? Request.ParsedURLParameters[0].Trim()
                            : "";

            if (!UInt64.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                !LogServer.Uploads.TryGet(id, out Upload) ||
                Upload is null)
            {
                NotFound = ErrorJSON(Request, HTTPStatusCode.NotFound, $"There is no upload '{text}'.");
                return false;
            }

            return true;

        }

        private Boolean TryGetUploadFile(HTTPRequest                             Request,
                                         [NotNullWhen(true)]  out UploadEvent?   Upload,
                                         [NotNullWhen(true)]  out String?        FilePath,
                                         [NotNullWhen(false)] out HTTPResponse?  Failed)
        {

            FilePath  = null;
            Failed    = null;

            if (!TryGetUpload(Request, out Upload, out Failed))
                return false;

            try
            {
                FilePath = LogServer.Uploads.FileOf(Upload);
            }
            catch (InvalidOperationException problem)
            {
                Failed = ErrorJSON(Request, HTTPStatusCode.InternalServerError, problem.Message);
                return false;
            }

            if (!File.Exists(FilePath))
            {
                Failed = ErrorJSON(Request, HTTPStatusCode.Gone, $"The file of upload {Upload.Id} is no longer on the disk.");
                return false;
            }

            return true;

        }

        #endregion

        #region (private static) TryText(JSON, Key, Required, out Text, out Problem)

        private static Boolean TryText(JObject                           JSON,
                                       String                            Key,
                                       Boolean                           Required,
                                       out String?                       Text,
                                       [NotNullWhen(false)] out String?  Problem)
        {

            Text     = null;
            Problem  = null;

            if (JSON[Key] is not JToken token || token.Type == JTokenType.Null ||
                (token.Type == JTokenType.String && String.IsNullOrWhiteSpace(token.Value<String>()) && !Required))
            {

                if (!Required)
                    return true;

                Problem = $"\"{Key}\" is missing.";
                return false;

            }

            if (token.Type != JTokenType.String || String.IsNullOrWhiteSpace(token.Value<String>()))
            {
                Problem = $"\"{Key}\" is text, and not empty.";
                return false;
            }

            Text = token.Value<String>()!.Trim();
            return true;

        }

        #endregion

        #region (private class) AutoClosingReadStream

        /// <summary>
        /// Disposes the underlying file stream immediately when the last byte
        /// has been read (or on error), so that Hermod's response writer does
        /// not leave an open handle waiting for garbage collection.
        /// </summary>
        private sealed class AutoClosingReadStream(Stream Inner) : Stream
        {

            private Boolean closed;

            public override Boolean CanRead   => !closed && Inner.CanRead;
            public override Boolean CanSeek   => false;
            public override Boolean CanWrite  => false;
            public override Int64   Length    => Inner.Length;
            public override Int64   Position  { get => Inner.Position; set => throw new NotSupportedException(); }

            public override Int32 Read(Byte[] Buffer, Int32 Offset, Int32 Count)
            {
                if (closed)
                    return 0;
                try
                {
                    var read = Inner.Read(Buffer, Offset, Count);
                    if (read == 0)
                        CloseInner();
                    return read;
                }
                catch
                {
                    CloseInner();
                    throw;
                }
            }

            public override async ValueTask<Int32> ReadAsync(Memory<Byte> Buffer, CancellationToken CancellationToken = default)
            {
                if (closed)
                    return 0;
                try
                {
                    var read = await Inner.ReadAsync(Buffer, CancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        CloseInner();
                    return read;
                }
                catch
                {
                    CloseInner();
                    throw;
                }
            }

            public override Task<Int32> ReadAsync(Byte[] Buffer, Int32 Offset, Int32 Count, CancellationToken CancellationToken)
                => ReadAsync(Buffer.AsMemory(Offset, Count), CancellationToken).AsTask();

            private void CloseInner()
            {
                if (!closed)
                {
                    closed = true;
                    Inner.Dispose();
                }
            }

            public override void Flush() { }
            public override Int64 Seek(Int64 Offset, SeekOrigin Origin) => throw new NotSupportedException();
            public override void SetLength(Int64 Value) => throw new NotSupportedException();
            public override void Write(Byte[] Buffer, Int32 Offset, Int32 Count) => throw new NotSupportedException();

            protected override void Dispose(Boolean Disposing)
            {
                if (Disposing)
                    CloseInner();
                base.Dispose(Disposing);
            }

        }

        #endregion

    }

}
