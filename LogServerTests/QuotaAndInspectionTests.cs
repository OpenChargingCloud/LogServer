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

using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

#endregion

namespace cloud.charging.open.LogServer.Tests
{

    /// <summary>
    /// Storage quotas, oldest-upload eviction, retention expiration, free-space
    /// floor, per-minute upload rate limiting, streaming downloads, and archive
    /// inspection / head-tail log previews (.zip, .tar.gz, .gz, text, binary).
    /// </summary>
    [TestFixture]
    public class QuotaAndInspectionTests
    {

        #region Data

        private sealed class ManualClock(DateTimeOffset Initial) : TimeProvider
        {
            private DateTimeOffset now = Initial;
            public void Advance(TimeSpan By) => now += By;
            public override DateTimeOffset GetUtcNow() => now;
        }

        private String          directory  = "";
        private LogServerNode?  node;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Path.GetTempPath(), "logserver-quota-" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(directory);
        }

        [TearDown]
        public async Task TearDown()
        {

            if (node is not null)
                await node.DisposeAsync();

            node = null;

            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception)
            { }

        }

        #endregion

        #region (private) Started(...) / UploaderClient(...) / AdminClient(...)

        private async Task<LogServerNode> Started(JObject               LogServerSection,
                                                  TimeProvider?         Clock      = null,
                                                  Func<String, Int64?>? FreeSpace  = null)
        {

            LogServerSection["httpListen"] = "127.0.0.1";

            var config = new JObject(
                             new JProperty("nts",                          JObject.Parse("""{ "groups": { "legal": { "enabled": false } } }""")),
                             new JProperty("ssh",                          JObject.Parse("""{ "enabled": false }""")),
                             new JProperty(LogServerSettings.SectionName,  LogServerSection)
                         );

            var configPath  = Path.Combine(directory, WWCPConfigFile.DefaultFileName);
            File.WriteAllText(configPath, config.ToString());

            var uploadPort  = TestPorts.Free();

            node = new LogServerNode(HTTPPort:          TestPorts.Free(),
                                     AccountsPath:      Path.Combine(directory, "accounts"),
                                     ConfigFile:        new WWCPConfigFile(configPath),
                                     CertificatesPath:  Path.Combine(directory, "certificates"),
                                     LogToConsole:      false,
                                     BridgeDebugLog:    false,
                                     CommandLine:       s => s with { HTTPPort = uploadPort },
                                     TimeProvider:      Clock,
                                     FreeSpace:         FreeSpace);

            await node.Start();
            return node;

        }

        private static async Task<HttpClient> UploaderClient(LogServerNode Node,
                                                             String        Id)
        {

            var made = await Node.AddUploader(Id, null, "test");
            Assert.That(made.Outcome, Is.EqualTo(UploaderChangeOutcome.Changed), made.Said);

            var http = new HttpClient {
                           BaseAddress = new Uri($"http://127.0.0.1:{Node.Settings.HTTPPort}/"),
                           Timeout     = TimeSpan.FromSeconds(30)
                       };

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                                                           "Basic",
                                                           Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Id}:{made.Password}"))
                                                       );
            return http;

        }

        private static async Task<HttpClient> AdminClient(LogServerNode Node)
        {

            var baseUri  = new Uri($"http://127.0.0.1:{Node.HTTPPort}/");
            var handler  = new HttpClientHandler { UseCookies = true };
            var http     = new HttpClient(handler) { BaseAddress = baseUri };

            http.DefaultRequestHeaders.Add("Origin", baseUri.ToString().TrimEnd('/'));

            const String adminPassword = "Test-Admin-Password-123!";
            Assert.That(Node.ExtAPI.TryGetUser(WWCPNode.DefaultAdminUser, out var root) && root is not null, Is.True);
            await Node.ExtAPI.ChangePassword([ root! ], adminPassword, SuppressNotifications: true);

            var login = await http.PostAsync("ext/login",
                                             new FormUrlEncodedContent([
                                                 new KeyValuePair<String, String>("login",    WWCPNode.DefaultAdminUser.ToString()),
                                                 new KeyValuePair<String, String>("password", adminPassword)
                                             ]));

            Assert.That(login.StatusCode, Is.EqualTo(HttpStatusCode.Created));
            return http;

        }

        #endregion


        [Test]
        public async Task QuotasRefuseWhenFull_AndEvictOldestWhenConfigured()
        {

            var clock = new ManualClock(DateTimeOffset.UtcNow.AddDays(-20));

            // 1. Refuse mode (evictOldest = false).
            var refusing = await Started(new JObject(
                                             new JProperty("maxUploadsPerStation", 2),
                                             new JProperty("maxTotalSize",         100),
                                             new JProperty("evictOldest",          false)
                                         ),
                                         Clock: clock);

            using (var cs1 = await UploaderClient(refusing, "CS001"))
            using (var cs2 = await UploaderClient(refusing, "CS002"))
            {
                Assert.That((await cs1.PutAsync("CS001/1.log", new ByteArrayContent(new Byte[30]))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
                clock.Advance(TimeSpan.FromSeconds(1));
                Assert.That((await cs1.PutAsync("CS001/2.log", new ByteArrayContent(new Byte[30]))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
                clock.Advance(TimeSpan.FromSeconds(1));

                var third = await cs1.PutAsync("CS001/3.log", new ByteArrayContent(new Byte[10]));
                Assert.That(third.StatusCode,       Is.EqualTo(HttpStatusCode.InsufficientStorage));
                Assert.That(refusing.Uploads.Count, Is.EqualTo(2));

                var tooBigForTotal = await cs2.PutAsync("CS002/big.log", new ByteArrayContent(new Byte[50]));
                Assert.That(tooBigForTotal.StatusCode, Is.EqualTo(HttpStatusCode.InsufficientStorage));
            }

            await refusing.DisposeAsync();
            node = null;
            Directory.Delete(directory, recursive: true);
            Directory.CreateDirectory(directory);

            // 2. Rolling archive mode (evictOldest = true).
            var rolling = await Started(new JObject(
                                            new JProperty("maxUploadsPerStation", 2),
                                            new JProperty("maxTotalSize",         70),
                                            new JProperty("evictOldest",          true)
                                        ),
                                        Clock: clock);

            using (var cs1 = await UploaderClient(rolling, "CS001"))
            using (var cs2 = await UploaderClient(rolling, "CS002"))
            {
                Assert.That((await cs1.PutAsync("CS001/a.log", new ByteArrayContent(new Byte[30]))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
                clock.Advance(TimeSpan.FromSeconds(1));
                Assert.That((await cs1.PutAsync("CS001/b.log", new ByteArrayContent(new Byte[30]))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
                clock.Advance(TimeSpan.FromSeconds(1));

                // Evicts a.log (per-station limit 2).
                Assert.That((await cs1.PutAsync("CS001/c.log", new ByteArrayContent(new Byte[30]))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
                clock.Advance(TimeSpan.FromSeconds(1));

                // CS002 adds 30 bytes -> total would be 90 > 70, evicts oldest overall (b.log).
                Assert.That((await cs2.PutAsync("CS002/d.log", new ByteArrayContent(new Byte[30]))).StatusCode, Is.EqualTo(HttpStatusCode.Created));

                Assert.Multiple(() => {
                    Assert.That(rolling.Uploads.All.Select(u => u.FileName), Is.EqualTo(new[] { "c.log", "d.log" }));
                    Assert.That(rolling.Uploads.EvictedCount,                Is.EqualTo(2));
                });
            }

        }

        [Test]
        public async Task RetentionDays_MinFreeSpace_AndRateLimit_EnforceOperationalBounds()
        {

            var clock      = new ManualClock(DateTimeOffset.UtcNow.AddDays(-20));
            var freeBytes  = 500L;

            var logServer  = await Started(new JObject(
                                               new JProperty("retentionDays",        7),
                                               new JProperty("minFreeSpace",         200),
                                               new JProperty("maxUploadsPerMinute",  2)
                                           ),
                                           Clock:     clock,
                                           FreeSpace: _ => freeBytes);

            using var cs1 = await UploaderClient(logServer, "CS001");

            Assert.That((await cs1.PutAsync("CS001/day0.log", new ByteArrayContent(new Byte[50]))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That((await cs1.PutAsync("CS001/day0-b.log", new ByteArrayContent(new Byte[50]))).StatusCode, Is.EqualTo(HttpStatusCode.Created));

            // Third upload within the same minute hits the rate limit (429).
            var rateLimited = await cs1.PutAsync("CS001/day0-c.log", new ByteArrayContent(new Byte[10]));
            Assert.That(rateLimited.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));

            // Advance 2 minutes: rate limit clears, but drop free disk space below minFreeSpace.
            clock.Advance(TimeSpan.FromMinutes(2));
            freeBytes = 150L;

            var lowDisk = await cs1.PutAsync("CS001/low-disk.log", new ByteArrayContent(new Byte[50]));
            Assert.That(lowDisk.StatusCode, Is.EqualTo(HttpStatusCode.InsufficientStorage));

            // Restore free space and advance 8 days: day0 uploads expire during maintenance.
            freeBytes = 10_000L;
            clock.Advance(TimeSpan.FromDays(8));
            logServer.RunMaintenance();

            Assert.Multiple(() => {
                Assert.That(logServer.Uploads.Count,        Is.Zero);
                Assert.That(logServer.Uploads.ExpiredCount, Is.EqualTo(2));
            });

        }

        [Test]
        public async Task StreamingDownload_AndArchiveInspectionAndPreview_WorkForZipTarGzGzipAndText()
        {

            var logServer  = await Started(new JObject());
            using var cs1  = await UploaderClient(logServer, "CS001");
            using var api  = await AdminClient(logServer);

            // 1. Build a .zip archive with a multi-line log and a binary blob.
            Byte[] zipBytes;
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var logEntry = zip.CreateEntry("logs/ocpp.log");
                    await using (var w = new StreamWriter(logEntry.Open(), new UTF8Encoding(false)))
                    {
                        for (var i = 1; i <= 300; i++)
                            await w.WriteLineAsync($"2026-12-13T01:00:{i % 60:00}Z line-{i:0000} {(i == 299 ? "ERROR faulted" : "INFO ok")}");
                    }

                    var binEntry = zip.CreateEntry("firmware/dump.bin");
                    await using (var b = binEntry.Open())
                        await b.WriteAsync(new Byte[] { 0x00, 0xFF, 0x10, 0x00, 0x42 });
                }
                zipBytes = ms.ToArray();
            }

            // 2. Build a .tar.gz archive with a system log.
            Byte[] tarGzBytes;
            using (var ms = new MemoryStream())
            {
                await using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                await using (var tar = new TarWriter(gz, leaveOpen: true))
                {
                    var content = "alpha\nbeta\ngamma\n"u8.ToArray();
                    var entry   = new PaxTarEntry(TarEntryType.RegularFile, "var/log/syslog") {
                                      DataStream = new MemoryStream(content)
                                  };
                    await tar.WriteEntryAsync(entry);
                }
                tarGzBytes = ms.ToArray();
            }

            // 3. Build a single .log.gz file.
            Byte[] gzBytes;
            using (var ms = new MemoryStream())
            {
                await using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                    await gz.WriteAsync("first line\nlast line\n"u8.ToArray());
                gzBytes = ms.ToArray();
            }

            var rZip   = JObject.Parse(await (await cs1.PutAsync("CS001/diagnostics.zip",   new ByteArrayContent(zipBytes))).  Content.ReadAsStringAsync());
            var rTarGz = JObject.Parse(await (await cs1.PutAsync("CS001/bundle.tar.gz",     new ByteArrayContent(tarGzBytes))).Content.ReadAsStringAsync());
            var rGz    = JObject.Parse(await (await cs1.PutAsync("CS001/ocpp.log.gz",       new ByteArrayContent(gzBytes))).   Content.ReadAsStringAsync());

            var zipId   = rZip  ["id"]!.Value<UInt64>();
            var tarGzId = rTarGz["id"]!.Value<UInt64>();
            var gzId    = rGz   ["id"]!.Value<UInt64>();

            // Inspect & preview ZIP (head, truncated tail, binary entry, single-entry download).
            var zipInspect  = JObject.Parse(await api.GetStringAsync($"api/v1/logServer/uploads/{zipId}/inspect"));
            var zipTail     = JObject.Parse(await api.GetStringAsync($"api/v1/logServer/uploads/{zipId}/preview?entry=logs/ocpp.log&mode=tail&maxBytes=1024"));
            var zipBin      = JObject.Parse(await api.GetStringAsync($"api/v1/logServer/uploads/{zipId}/preview?entry=firmware/dump.bin"));
            var extracted   = await api.GetStringAsync($"api/v1/logServer/uploads/{zipId}/entry?path=logs/ocpp.log&inline=true");

            // Inspect & preview TAR.GZ and single GZIP.
            var tarInspect  = JObject.Parse(await api.GetStringAsync($"api/v1/logServer/uploads/{tarGzId}/inspect"));
            var tarPreview  = JObject.Parse(await api.GetStringAsync($"api/v1/logServer/uploads/{tarGzId}/preview?entry=var/log/syslog"));
            var gzInspect   = JObject.Parse(await api.GetStringAsync($"api/v1/logServer/uploads/{gzId}/inspect"));
            var gzPreview   = JObject.Parse(await api.GetStringAsync($"api/v1/logServer/uploads/{gzId}/preview?mode=tail"));

            // Streaming full file download + HEAD + immediate delete (verifying no open file handle remains on Windows).
            using var headResp = await api.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"api/v1/logServer/uploads/{zipId}/file"));
            var downloaded     = await api.GetByteArrayAsync($"api/v1/logServer/uploads/{zipId}/file");
            var removed        = await api.PostAsync($"api/v1/logServer/uploads/{zipId}/remove", new StringContent("{}", Encoding.UTF8, "application/json"));

            Assert.Multiple(() => {
                Assert.That(zipInspect["kind"]!.Value<String>(),             Is.EqualTo("zip"));
                Assert.That(zipInspect["entries"]!.Count(),                  Is.EqualTo(2));
                Assert.That(zipTail["truncated"]!.Value<Boolean>(),          Is.True);
                Assert.That(zipTail["mode"]!.Value<String>(),                Is.EqualTo("tail"));
                Assert.That(zipTail["text"]!.Value<String>(),                Does.Contain("line-0299 ERROR faulted"));
                Assert.That(zipBin["binary"]!.Value<Boolean>(),              Is.True);
                Assert.That(extracted,                                       Does.StartWith("2026-12-13T01:00:01Z line-0001"));

                Assert.That(tarInspect["kind"]!.Value<String>(),             Is.EqualTo("tar.gz"));
                Assert.That(tarPreview["text"]!.Value<String>(),             Is.EqualTo("alpha\nbeta\ngamma\n"));

                Assert.That(gzInspect["kind"]!.Value<String>(),              Is.EqualTo("gzip"));
                Assert.That(gzPreview["text"]!.Value<String>(),              Is.EqualTo("first line\nlast line\n"));

                Assert.That(headResp.StatusCode,                             Is.EqualTo(HttpStatusCode.OK));
                Assert.That(headResp.Content.Headers.ContentLength,          Is.EqualTo(zipBytes.LongLength));
                Assert.That(downloaded,                                      Is.EqualTo(zipBytes));
                Assert.That(removed.StatusCode,                              Is.EqualTo(HttpStatusCode.OK));
                Assert.That(logServer.Uploads.TryGet(zipId, out _),          Is.False);
            });

        }

    }

}
