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

using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.Mail;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Client;
using org.GraphDefined.Vanaheimr.Hermod.SSH.SFTP;

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.SecureShell;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.LogServer.CommandLine;

#endregion

namespace cloud.charging.open.LogServer.Tests
{

    /// <summary>
    /// End-to-end tests for mTLS client certificates on the upload port,
    /// uploader SSH public key management over the JSON API, search &amp; bulk
    /// actions (bulk remove + streaming .zip archive + CLI commands), and
    /// runtime configuration updates (<c>PUT /api/v1/logServer/settings</c>
    /// and <c>Reload()</c>).
    /// </summary>
    [TestFixture]
    public class RuntimeAndSecurityTests
    {

        #region Data

        private String          directory   = "";
        private String          configPath  = "";
        private LogServerNode?  node;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void SetUp()
        {
            directory   = Path.Combine(Path.GetTempPath(), "logserver-rt-" + Guid.NewGuid().ToString("N")[..12]);
            configPath  = Path.Combine(directory, WWCPConfigFile.DefaultFileName);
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

        #region Helpers

        private async Task<LogServerNode> Started(JObject?  LogServerSection  = null,
                                                  Boolean   EnableSSH         = false)
        {

            var section = LogServerSection ?? new JObject();
            section["httpListen"] = "127.0.0.1";

            node = await TestPorts.StartedOnFreshPorts(() => {

                var sshSection = EnableSSH
                                     ? new JObject(
                                           new JProperty("enabled",   true),
                                           new JProperty("port",      TestPorts.Free().ToUInt16()),
                                           new JProperty("passwords", false)
                                       )
                                     : JObject.Parse("""{ "enabled": false }""");

                section["httpPort"] = TestPorts.Free().ToUInt16();

                var config = new JObject(
                                 new JProperty("nts",                          JObject.Parse("""{ "groups": { "legal": { "enabled": false } } }""")),
                                 new JProperty("ssh",                          sshSection),
                                 new JProperty(LogServerSettings.SectionName,  section)
                             );

                File.WriteAllText(configPath, config.ToString());

                return new LogServerNode(HTTPPort:          TestPorts.Free(),
                                         AccountsPath:      Path.Combine(directory, "accounts"),
                                         ConfigFile:        new WWCPConfigFile(configPath),
                                         CertificatesPath:  Path.Combine(directory, "certificates"),
                                         LogToConsole:      false,
                                         BridgeDebugLog:    false,
                                         SSH:               EnableSSH ? new SSHSettings() : null);

            });

            return node;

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

        private static (X509Certificate2 RootCert, ECDsa RootKey) MakeRootCA(String CommonName)
        {

            var key  = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req  = new CertificateRequest($"CN={CommonName}", key, HashAlgorithmName.SHA256);

            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false));

            var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddDays(10));
            return (cert, key);

        }

        private static X509Certificate2 MakeClientCertificate(String            CommonName,
                                                              X509Certificate2  IssuerCert,
                                                              ECDsa             IssuerKey)
        {

            using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req             = new CertificateRequest($"CN={CommonName}", clientKey, HashAlgorithmName.SHA256);

            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.2") ], critical: false));

            Span<Byte> serial = stackalloc Byte[12];
            RandomNumberGenerator.Fill(serial);
            serial[0] &= 0x7F;

            using var signed      = req.Create(IssuerCert, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(5), serial);
            using var withKey     = signed.CopyWithPrivateKey(clientKey);

            // Reload via PKCS#12 so Windows SChannel can use the private key in TLS ClientCertificateVerify.
            return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), password: null);

        }

        private static HttpClient HttpsUploadClient(LogServerNode      Node,
                                                    X509Certificate2?  ClientCertificate  = null,
                                                    String?            BasicUser          = null,
                                                    String?            BasicPassword      = null)
        {

            var handler = new SocketsHttpHandler();
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;

            if (ClientCertificate is not null)
                handler.SslOptions.ClientCertificates = [ ClientCertificate ];

            var http = new HttpClient(handler) {
                           BaseAddress = new Uri($"https://127.0.0.1:{Node.Settings.HTTPPort}/"),
                           Timeout     = TimeSpan.FromSeconds(15)
                       };

            if (BasicUser is not null && BasicPassword is not null)
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                                                               "Basic",
                                                               Convert.ToBase64String(Encoding.UTF8.GetBytes($"{BasicUser}:{BasicPassword}"))
                                                           );

            return http;

        }

        #endregion


        [Test]
        public async Task MutualTlsRequireAndAllow_AcceptTrustedClientCertificates_FallbackToBasicInAllow_AndRefuseUntrustedOrRevokedRole()
        {

            // Server TLS certificate for the upload port.
            using var serverKey  = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var serverReq        = new CertificateRequest("CN=uploads.mtls.test", serverKey, HashAlgorithmName.SHA256);
            serverReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.1") ], false));
            var san              = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            serverReq.CertificateExtensions.Add(san.Build());
            using var serverCert = serverReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));

            var serverPemPath    = Path.Combine(directory, "upload-server.pem");
            File.WriteAllText(serverPemPath, serverCert.ExportCertificatePem() + "\n" + serverKey.ExportPkcs8PrivateKeyPem() + "\n");

            var (trustedRoot, trustedKey)  = MakeRootCA("Trusted Fleet Client Root");
            var (rogueRoot,   rogueKey)    = MakeRootCA("Rogue Client Root");

            using var _tr = trustedRoot;
            using var _tk = trustedKey;
            using var _rr = rogueRoot;
            using var _rk = rogueKey;

            using var validClientCert = MakeClientCertificate("CS-MTLS-01", trustedRoot, trustedKey);
            using var rogueClientCert = MakeClientCertificate("CS-ROGUE",   rogueRoot,   rogueKey);

            var logServer = await Started(new JObject(
                                              new JProperty("tls", new JObject(
                                                  new JProperty("certificate", new JObject(
                                                      new JProperty("fullchain", "upload-server.pem")
                                                  ))
                                              )),
                                              new JProperty("clientCertificates", "require")
                                          ));

            var rootBytes = Encoding.UTF8.GetBytes(trustedRoot.ExportCertificatePem());
            Assert.That(logServer.Certificates.Import(rootBytes, CertificateKind.ClientRoot, "Fleet Root", null, out _, out var importError),
                        Is.True, importError);

            var basicAccount = await logServer.AddUploader("CS-BASIC-01", null, "test");
            Assert.That(basicAccount.Outcome, Is.EqualTo(UploaderChangeOutcome.Changed));

            // 1. "require": valid client certificate uploads without Basic Auth.
            using (var mtlsClient = HttpsUploadClient(logServer, validClientCert))
            {
                var put = await mtlsClient.PutAsync("diagnostics.log", new ByteArrayContent("mtls payload\n"u8.ToArray()));
                Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.Created), await put.Content.ReadAsStringAsync());
            }

            Assert.Multiple(() => {
                Assert.That(logServer.Uploads.Count,                  Is.EqualTo(1));
                Assert.That(logServer.Uploads.Latest!.Uploader,       Is.EqualTo("CS-MTLS-01"));
                Assert.That(logServer.Uploads.Latest!.ChargingStation, Is.EqualTo("CS-MTLS-01"));
            });

            // 2. "require": client without a certificate is rejected even with valid Basic Auth.
            using (var noCertClient = HttpsUploadClient(logServer, null, "CS-BASIC-01", basicAccount.Password))
            {
                var failed = false;
                try
                {
                    var resp = await noCertClient.PutAsync("CS-BASIC-01/nope.log", new ByteArrayContent("no cert"u8.ToArray()));
                    failed = !resp.IsSuccessStatusCode;
                }
                catch (HttpRequestException)
                {
                    failed = true;
                }
                catch (AuthenticationException)
                {
                    failed = true;
                }

                Assert.That(failed, Is.True, "without a client certificate, 'require' must reject the upload");
            }

            // 3. "require": untrusted client certificate is rejected at the TLS handshake.
            using (var rogueClient = HttpsUploadClient(logServer, rogueClientCert))
            {
                var rogueRejected = false;
                try
                {
                    var resp = await rogueClient.PutAsync("rogue.log", new ByteArrayContent("rogue"u8.ToArray()));
                    rogueRejected = !resp.IsSuccessStatusCode;
                }
                catch (Exception problem) when (problem is HttpRequestException or AuthenticationException)
                {
                    rogueRejected = true;
                }

                Assert.That(rogueRejected, Is.True, "an untrusted client certificate must be rejected");
            }

            // 4. Switch live to "allow": client without cert falls back to Basic Auth, while valid client cert still works.
            var switched = await logServer.TryUpdateSettings(new JObject(new JProperty("clientCertificates", "allow")), "test");
            Assert.That(switched.Outcome, Is.EqualTo(LogServerSettingsChangeOutcome.Changed), switched.Said);

            using (var basicFallback = HttpsUploadClient(logServer, null, "CS-BASIC-01", basicAccount.Password))
            {
                var put = await basicFallback.PutAsync("CS-BASIC-01/fallback.log", new ByteArrayContent("basic fallback\n"u8.ToArray()));
                Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.Created), await put.Content.ReadAsStringAsync());
            }

            Assert.That(logServer.Uploads.Count, Is.EqualTo(2));

            // 5. If an account matching the client certificate's CN exists and is removed from the uploader role, mTLS is refused 403.
            await logServer.AddUploader("CS-MTLS-01", null, "test");
            await logServer.RemoveUploader("CS-MTLS-01", "test");

            using (var revokedRoleClient = HttpsUploadClient(logServer, validClientCert))
            {
                var put = await revokedRoleClient.PutAsync("revoked.log", new ByteArrayContent("revoked"u8.ToArray()));
                Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            }

        }


        [Test]
        public async Task UploaderSshKeysOverHttpApi_AcceptOpenSshAndPutty_RejectPrivateKeys_AuthenticateSftp_AndRevokeImmediately()
        {

            var logServer  = await Started(new JObject(new JProperty("http", false)), EnableSSH: true);
            using var admin = await AdminClient(logServer);

            var edKey      = SshHostKey.GenerateEd25519();
            var pubKey     = SshPublicKey.FromHostKey(edKey, "cs-ssh-1@yard");
            var openSshPub = pubKey.ToAuthorizedKeyLine();

            var edKey2     = SshHostKey.GenerateEd25519();
            var puttyPub   = SshPublicKey.FromHostKey(edKey2, "putty-key").ToRfc4716();

            // 1. Create uploader via POST /api/v1/logServer/uploaders.
            var created = await admin.PostAsync("api/v1/logServer/uploaders",
                                                new StringContent(new JObject(new JProperty("id", "CS-SSH-1")).ToString(), Encoding.UTF8, "application/json"));
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            // 2. Reject a private key pasted by mistake.
            var badPrivate = await admin.PostAsync("api/v1/logServer/uploaders/sshKeys",
                                                   new StringContent(new JObject(
                                                       new JProperty("id",  "CS-SSH-1"),
                                                       new JProperty("key", "-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----")
                                                   ).ToString(), Encoding.UTF8, "application/json"));
            Assert.That(badPrivate.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

            // 3. Add OpenSSH .pub key and PuTTY RFC 4716 public key via JSON API.
            var add1 = await admin.PostAsync("api/v1/logServer/uploaders/sshKeys",
                                             new StringContent(new JObject(
                                                 new JProperty("id",    "CS-SSH-1"),
                                                 new JProperty("key",   openSshPub),
                                                 new JProperty("label", "Primary modem")
                                             ).ToString(), Encoding.UTF8, "application/json"));
            Assert.That(add1.StatusCode, Is.EqualTo(HttpStatusCode.OK), await add1.Content.ReadAsStringAsync());

            var add2 = await admin.PostAsync("api/v1/logServer/uploaders/sshKeys",
                                             new StringContent(new JObject(
                                                 new JProperty("id",    "CS-SSH-1"),
                                                 new JProperty("key",   puttyPub),
                                                 new JProperty("label", "Backup PuTTY")
                                             ).ToString(), Encoding.UTF8, "application/json"));
            Assert.That(add2.StatusCode, Is.EqualTo(HttpStatusCode.OK), await add2.Content.ReadAsStringAsync());

            var listed = JArray.Parse(await (await admin.GetAsync("api/v1/logServer/uploaders")).Content.ReadAsStringAsync());
            var sshKeys = (JArray) listed[0]["sshKeys"]!;
            Assert.That(sshKeys.Count, Is.EqualTo(2));

            var fp1 = sshKeys[0]["fingerprint"]!.Value<String>()!;

            // 4. Sign in over SFTP using edKey (SSH passwords are disabled!) and upload a file.
            await using (var ssh = await SSHClient.Connect("127.0.0.1",
                                                           logServer.SSHPort!.Value,
                                                           new SSHClientOptions {
                                                               Username       = User_Id.Parse("CS-SSH-1"),
                                                               VerifyHostKey  = blob => logServer.SSHHostKey == $"ssh-ed25519 {SshFingerprint.Sha256(blob)}",
                                                               Credentials    = [ edKey ]
                                                           }))
            {
                await using var sftp = await ssh.OpenSFTPClient();
                await sftp.UploadAsync("/upload/from-api-key.log", "uploaded via API-managed SSH key\n"u8.ToArray());
            }

            Assert.That(logServer.Uploads.Count, Is.EqualTo(1));

            // 5. Revoke fp1 via POST /api/v1/logServer/uploaders/sshKeys/remove -> SFTP sign-in with edKey now fails.
            var removed = await admin.PostAsync("api/v1/logServer/uploaders/sshKeys/remove",
                                                new StringContent(new JObject(
                                                    new JProperty("id",          "CS-SSH-1"),
                                                    new JProperty("fingerprint", fp1)
                                                ).ToString(), Encoding.UTF8, "application/json"));
            Assert.That(removed.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            var rejectedAfterRevoke = false;
            try
            {
                await using var sshAgain = await SSHClient.Connect("127.0.0.1",
                                                                   logServer.SSHPort!.Value,
                                                                   new SSHClientOptions {
                                                                       Username       = User_Id.Parse("CS-SSH-1"),
                                                                       VerifyHostKey  = _ => true,
                                                                       Credentials    = [ edKey ]
                                                                   });
            }
            catch
            {
                rejectedAfterRevoke = true;
            }

            Assert.That(rejectedAfterRevoke, Is.True, "revoked SSH key must no longer authenticate over SFTP");

        }


        [Test]
        public async Task SearchBulkRemoveAndZipArchive_WorkOverHttpApiAndCommandLine()
        {

            var logServer   = await Started(new JObject(new JProperty("anonymousHTTP", true)));
            using var admin = await AdminClient(logServer);
            using var put   = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{logServer.Settings.HTTPPort}/") };

            var payloadA    = Encoding.UTF8.GetBytes("alpha inverter fault\n");
            var payloadB    = Encoding.UTF8.GetBytes("beta contactor warning\n");
            var payloadC    = Encoding.UTF8.GetBytes("gamma firmware trace\n");

            Assert.That((await put.PutAsync("CS-ALPHA/inverter-fault.log", new ByteArrayContent(payloadA))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That((await put.PutAsync("CS-BETA/contactor.log",       new ByteArrayContent(payloadB))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That((await put.PutAsync("CS-BETA/firmware-trace.log",  new ByteArrayContent(payloadC))).StatusCode, Is.EqualTo(HttpStatusCode.Created));

            var firstShaPrefix = logServer.Uploads.All[0].SHA256[..12];

            // 1. Search via HTTP API (by file name and by SHA-256 prefix and by #id).
            var byName = JObject.Parse(await (await admin.GetAsync("api/v1/logServer/uploads?search=inverter")).Content.ReadAsStringAsync());
            var bySha  = JObject.Parse(await (await admin.GetAsync($"api/v1/logServer/uploads?search={firstShaPrefix}")).Content.ReadAsStringAsync());
            var byId   = JObject.Parse(await (await admin.GetAsync("api/v1/logServer/uploads?search=%232")).Content.ReadAsStringAsync());

            Assert.Multiple(() => {
                Assert.That(byName["total"]!.Value<Int32>(),                    Is.EqualTo(1));
                Assert.That(bySha ["total"]!.Value<Int32>(),                    Is.EqualTo(1));
                Assert.That(byId  ["uploads"]![0]!["id"]!.Value<Int32>(),       Is.EqualTo(2));
            });

            // 2. CLI `uploads search` command.
            var cli       = new LogServerCLI(logServer);
            var cliCmd    = new UploadsCommand(cli);
            var cliFound  = await cliCmd.Execute([ "uploads", "search", "firmware" ], CancellationToken.None);
            Assert.That(String.Join("\n", cliFound), Does.Contain("firmware-trace.log"));

            // 3. Multi-upload .zip archive download (`GET /api/v1/logServer/uploads/archive?ids=1,3`).
            var zipResp = await admin.GetAsync("api/v1/logServer/uploads/archive?ids=1,3");
            Assert.That(zipResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            var zipBytes = await zipResp.Content.ReadAsByteArrayAsync();
            using (var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read))
            {
                Assert.That(zip.Entries, Has.Count.EqualTo(2));

                using var reader1 = new StreamReader(zip.Entries[0].Open(), Encoding.UTF8);
                using var reader2 = new StreamReader(zip.Entries[1].Open(), Encoding.UTF8);

                Assert.Multiple(() => {
                    Assert.That(zip.Entries[0].FullName, Does.Contain("CS-ALPHA/1_inverter-fault.log"));
                    Assert.That(reader1.ReadToEnd(),     Is.EqualTo("alpha inverter fault\n"));
                    Assert.That(zip.Entries[1].FullName, Does.Contain("CS-BETA/3_firmware-trace.log"));
                    Assert.That(reader2.ReadToEnd(),     Is.EqualTo("gamma firmware trace\n"));
                });
            }

            // 4. Bulk remove by IDs over HTTP API (`POST /api/v1/logServer/uploads/remove`).
            var bulkRemoved = await admin.PostAsync("api/v1/logServer/uploads/remove",
                                                    new StringContent("""{ "ids": [ 1, 2 ] }""", Encoding.UTF8, "application/json"));
            Assert.That(bulkRemoved.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            var bulkJson = JObject.Parse(await bulkRemoved.Content.ReadAsStringAsync());
            Assert.Multiple(() => {
                Assert.That(bulkJson["removed"]!.Value<Int32>(), Is.EqualTo(2));
                Assert.That(logServer.Uploads.Count,             Is.EqualTo(1));
            });

            // 5. CLI `uploads remove station CS-BETA`.
            var cliRemoved = await cliCmd.Execute([ "uploads", "remove", "station", "CS-BETA" ], CancellationToken.None);
            Assert.Multiple(() => {
                Assert.That(String.Join("\n", cliRemoved), Does.Contain("1 upload(s)"));
                Assert.That(logServer.Uploads.Count,       Is.EqualTo(0));
            });

        }


        [Test]
        public async Task RuntimeSettingsPutAndReload_PersistToConfigurationJson_ApplyImmediately_AndEnforcePermissions()
        {

            var logServer   = await Started(new JObject(new JProperty("anonymousHTTP", true)));
            using var admin = await AdminClient(logServer);
            using var put   = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{logServer.Settings.HTTPPort}/") };

            // 1. Operator without configuration:edit is refused 403 on PUT /api/v1/logServer/settings.
            Assert.That(logServer.ExtAPI.TryGetOrganization(Organization_Id.Parse(logServer.Kind.Organization), out var org) && org is Organization, Is.True);
            var opUser = await logServer.ExtAPI.CreateUser(User_Id.Parse("op-readonly"),
                                                           I18NString.Create(Languages.en, "Operator"),
                                                           SimpleEMailAddress.Parse("op-readonly@localhost"),
                                                           User2OrganizationEdgeLabel.IsMember,
                                                           (Organization) org!,
                                                           Password:                  "Op-Password-123!",
                                                           SkipDefaultNotifications:  true,
                                                           SkipNewUserEMail:          true,
                                                           SkipNewUserNotifications:  true,
                                                           AcceptedEULA:              DateTimeOffset.UtcNow.AddSeconds(-1),
                                                           IsAuthenticated:           true);
            Assert.That(logServer.ExtAPI.TryGetUserGroup(UserGroup_Id.Parse(LogServerAccess.Operator.Name), out var opGroup) && opGroup is UserGroup, Is.True);
            await logServer.ExtAPI.AddUserToUserGroup((User) opUser!, User2UserGroupEdgeLabel.IsMember, (UserGroup) opGroup!);

            var opBase = new Uri($"http://127.0.0.1:{logServer.HTTPPort}/");
            using (var opHttp = new HttpClient(new HttpClientHandler { UseCookies = true }) { BaseAddress = opBase })
            {
                opHttp.DefaultRequestHeaders.Add("Origin", opBase.ToString().TrimEnd('/'));
                await opHttp.PostAsync("ext/login", new FormUrlEncodedContent([
                    new KeyValuePair<String, String>("login",    "op-readonly"),
                    new KeyValuePair<String, String>("password", "Op-Password-123!")
                ]));

                var forbidden = await opHttp.PutAsync("api/v1/logServer/settings",
                                                      new StringContent("""{ "maxUploads": 5 }""", Encoding.UTF8, "application/json"));
                Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            }

            // 2. Admin tightens maxTotalSize to 20 bytes and publicURL at runtime -> persisted and enforced immediately.
            var updated = await admin.PutAsync("api/v1/logServer/settings",
                                               new StringContent("""{ "maxTotalSize": 20, "publicURL": "https://logs.fleet.example.org/" }""",
                                                                 Encoding.UTF8, "application/json"));
            Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK), await updated.Content.ReadAsStringAsync());

            var onDisk = JObject.Parse(File.ReadAllText(configPath));
            Assert.Multiple(() => {
                Assert.That(onDisk["nts"],                                            Is.Not.Null, "other configuration sections stay untouched");
                Assert.That(onDisk["logServer"]!["maxTotalSize"]!.Value<Int64>(),     Is.EqualTo(20));
                Assert.That(logServer.UploadURL.ToString(),                           Is.EqualTo("https://logs.fleet.example.org/"));
            });

            var tooBig = await put.PutAsync("CS001/big.log", new ByteArrayContent(new Byte[30]));
            Assert.That(tooBig.StatusCode, Is.EqualTo(HttpStatusCode.InsufficientStorage), "updated maxTotalSize takes effect without restart");

            // 3. Clearing maxTotalSize to null removes the limit immediately and takes the key out of configuration.json.
            var cleared = await admin.PutAsync("api/v1/logServer/settings",
                                               new StringContent("""{ "maxTotalSize": null }""", Encoding.UTF8, "application/json"));
            Assert.That(cleared.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            var afterClear = await put.PutAsync("CS001/big.log", new ByteArrayContent(new Byte[30]));
            Assert.That(afterClear.StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That(JObject.Parse(File.ReadAllText(configPath))["logServer"]!["maxTotalSize"], Is.Null);

            // 4. Editing configuration.json on disk and calling Reload() (SIGHUP) updates live settings.
            var editedDisk = JObject.Parse(File.ReadAllText(configPath));
            editedDisk["logServer"]!["anonymousHTTP"] = false;
            editedDisk["logServer"]!["maxUploads"]    = 5;
            File.WriteAllText(configPath, editedDisk.ToString());

            await logServer.Reload();

            Assert.Multiple(() => {
                Assert.That(logServer.Settings.AnonymousHTTP,  Is.False);
                Assert.That(logServer.Settings.MaxUploads,     Is.EqualTo(5));
            });

            var anonAfterReload = await put.PutAsync("CS001/anon.log", new ByteArrayContent(new Byte[5]));
            Assert.That(anonAfterReload.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "Reload() applied anonymousHTTP=false live");

        }


        [Test]
        public async Task PerUploaderStationBinding_PinsSingleStationsByDefault_SupportsAllowlistAndAnyStation_AcrossHttpMtlsAndCli_AndPersistsAcrossRestart()
        {

            // TLS + optional mTLS so we can test both Basic Auth uploaders and mTLS client certificates in one run.
            using var serverKey  = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var serverReq        = new CertificateRequest("CN=uploads.binding.test", serverKey, HashAlgorithmName.SHA256);
            serverReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.1") ], false));
            var san              = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            serverReq.CertificateExtensions.Add(san.Build());
            using var serverCert = serverReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));

            File.WriteAllText(Path.Combine(directory, "binding-server.pem"),
                              serverCert.ExportCertificatePem() + "\n" + serverKey.ExportPkcs8PrivateKeyPem() + "\n");

            var (trustedRoot, trustedKey) = MakeRootCA("Station Binding Client Root");
            using var _tr = trustedRoot;
            using var _tk = trustedKey;

            using var mtlsStationCert = MakeClientCertificate("CS-MTLS-99",  trustedRoot, trustedKey);
            using var mtlsBackendCert = MakeClientCertificate("backend-tls", trustedRoot, trustedKey);

            var section = new JObject(
                              new JProperty("tls", new JObject(
                                  new JProperty("certificate", new JObject(
                                      new JProperty("fullchain", "binding-server.pem")
                                  ))
                              )),
                              new JProperty("clientCertificates", "allow")
                          );

            var logServer   = await Started(section);
            using var admin = await AdminClient(logServer);

            Assert.That(logServer.Certificates.Import(Encoding.UTF8.GetBytes(trustedRoot.ExportCertificatePem()),
                                                      CertificateKind.ClientRoot,
                                                      "Station Binding Root",
                                                      null,
                                                      out _,
                                                      out var importError),
                        Is.True, importError);

            // 1. Default single-station uploader via POST /api/v1/logServer/uploaders.
            var createdResp = await admin.PostAsync("api/v1/logServer/uploaders",
                                                    new StringContent("""{ "id": "CS001", "name": "Bay 1" }""", Encoding.UTF8, "application/json"));
            Assert.That(createdResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var createdJson = JObject.Parse(await createdResp.Content.ReadAsStringAsync());
            var cs1Password = createdJson["password"]!.Value<String>()!;

            using (var cs1 = HttpsUploadClient(logServer, null, "CS001", cs1Password))
            {
                Assert.That((await cs1.PutAsync("boot.log",       new ByteArrayContent("ok1"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
                Assert.That((await cs1.PutAsync("cs001/boot.log", new ByteArrayContent("ok2"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Created), "station match is case-insensitive");
                Assert.That((await cs1.PutAsync("CS002/spoof.log", new ByteArrayContent("bad"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            }

            // 2. Grant an explicit station allowlist [ "CS-NORTH-1", "CS-NORTH-2" ] to a site gateway over HTTP API.
            var gatewayResp = await admin.PostAsync("api/v1/logServer/uploaders",
                                                    new StringContent("""{ "id": "gateway-north", "allowedStations": [ "CS-NORTH-1", "CS-NORTH-2" ] }""",
                                                                      Encoding.UTF8, "application/json"));
            Assert.That(gatewayResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), await gatewayResp.Content.ReadAsStringAsync());
            var gwPassword = JObject.Parse(await gatewayResp.Content.ReadAsStringAsync())["password"]!.Value<String>()!;

            using (var gw = HttpsUploadClient(logServer, null, "gateway-north", gwPassword))
            {
                Assert.That((await gw.PutAsync("CS-NORTH-1/a.log", new ByteArrayContent("n1"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
                Assert.That((await gw.PutAsync("CS-NORTH-2/b.log", new ByteArrayContent("n2"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
                Assert.That((await gw.PutAsync("CS-SOUTH-1/c.log", new ByteArrayContent("s1"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
                Assert.That((await gw.PutAsync("unscoped.log",     new ByteArrayContent("gw"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden),
                            "gateway-north is not itself in its allowedStations list");
            }

            // 3. Reject invalid station names or conflicting anyStation + allowedStations on POST /api/v1/logServer/uploaders/stations.
            var badTraversal = await admin.PostAsync("api/v1/logServer/uploaders/stations",
                                                     new StringContent("""{ "id": "CS001", "allowedStations": [ "../escape" ] }""",
                                                                       Encoding.UTF8, "application/json"));
            Assert.That(badTraversal.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

            var badConflict = await admin.PostAsync("api/v1/logServer/uploaders/stations",
                                                    new StringContent("""{ "id": "CS001", "anyStation": true, "allowedStations": [ "CS001" ] }""",
                                                                      Encoding.UTF8, "application/json"));
            Assert.That(badConflict.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

            // 4. mTLS client certificate CN=CS-MTLS-99 is also pinned to its own station by default,
            //    while CN=backend-tls granted anyStation via CLI `uploaders add backend-tls --any-station` may upload for any station.
            using (var mtlsSingle = HttpsUploadClient(logServer, mtlsStationCert))
            {
                Assert.That((await mtlsSingle.PutAsync("CS-MTLS-99/diag.log", new ByteArrayContent("m1"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
                Assert.That((await mtlsSingle.PutAsync("CS-OTHER/spoof.log",  new ByteArrayContent("m2"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            }

            var cli         = new LogServerCLI(logServer);
            var uploadersCli = new UploadersCommand(cli);

            var addedBackend = await uploadersCli.Execute([ "uploaders", "add", "backend-tls", "--any-station", "TLS Fleet Backend" ], CancellationToken.None);
            Assert.That(String.Join("\n", addedBackend), Does.Contain("any charging station"));

            using (var mtlsBackend = HttpsUploadClient(logServer, mtlsBackendCert))
            {
                Assert.That((await mtlsBackend.PutAsync("CS-FLEET-1/one.log", new ByteArrayContent("f1"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
                Assert.That((await mtlsBackend.PutAsync("CS-FLEET-2/two.log", new ByteArrayContent("f2"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
            }

            // 5. CLI `uploaders stations` updates CS001 to CS001 + CS002, and `uploaders` lists the scopes.
            var cliGranted = await uploadersCli.Execute([ "uploaders", "stations", "CS001", "CS001", "CS002" ], CancellationToken.None);
            Assert.That(String.Join("\n", cliGranted), Does.Contain("'CS001', 'CS002'"));

            var cliListing = String.Join("\n", await uploadersCli.Execute([ "uploaders" ], CancellationToken.None));
            Assert.Multiple(() => {
                Assert.That(cliListing, Does.Contain("[any station]"));
                Assert.That(cliListing, Does.Contain("[stations: CS001, CS002]"));
            });

            // 6. Restart on the same AccountsPath -> uploader-stations.json persists every station scope.
            var accountsFile = Path.Combine(logServer.AccountsPath, LogServerNode.UploaderStationsFileName);
            Assert.That(File.Exists(accountsFile), Is.True, "uploader-stations.json must be persisted in AccountsPath");

            await logServer.DisposeAsync();
            node = null;

            var restarted = await Started((JObject) section.DeepClone());

            Assert.Multiple(() => {
                Assert.That(restarted.GetUploaderStationScope("backend-tls").AnyStation,  Is.True);
                Assert.That(restarted.GetUploaderStationScope("CS001").Stations,          Is.EqualTo(new[] { "CS001", "CS002" }));
                Assert.That(restarted.GetUploaderStationScope("gateway-north").Stations,  Is.EqualTo(new[] { "CS-NORTH-1", "CS-NORTH-2" }));
                Assert.That(restarted.WhyMayNotUploadForStation("CS001", "CS002"),        Is.Null);
                Assert.That(restarted.WhyMayNotUploadForStation("CS001", "CS003"),        Is.Not.Null);
            });

        }


        [Test]
        public async Task PausingAndEnablingAnUploader_BlocksHttpMtlsAndActiveSftpImmediately_PreservesCredentialsAndStationScope_AndResumesCleanly()
        {

            using var serverKey  = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var serverReq        = new CertificateRequest("CN=uploads.pause.test", serverKey, HashAlgorithmName.SHA256);
            serverReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.1") ], false));
            var san              = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            serverReq.CertificateExtensions.Add(san.Build());
            using var serverCert = serverReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));

            File.WriteAllText(Path.Combine(directory, "pause-server.pem"),
                              serverCert.ExportCertificatePem() + "\n" + serverKey.ExportPkcs8PrivateKeyPem() + "\n");

            var (trustedRoot, trustedKey) = MakeRootCA("Pause Test Client Root");
            using var _tr = trustedRoot;
            using var _tk = trustedKey;
            using var mtlsCert = MakeClientCertificate("CS-PAUSE-1", trustedRoot, trustedKey);

            var logServer = await Started(new JObject(
                                              new JProperty("tls", new JObject(
                                                  new JProperty("certificate", new JObject(
                                                      new JProperty("fullchain", "pause-server.pem")
                                                  ))
                                              )),
                                              new JProperty("clientCertificates", "allow")
                                          ),
                                          EnableSSH: true);

            using var admin = await AdminClient(logServer);

            Assert.That(logServer.Certificates.Import(Encoding.UTF8.GetBytes(trustedRoot.ExportCertificatePem()),
                                                      CertificateKind.ClientRoot,
                                                      "Pause Client Root",
                                                      null,
                                                      out _,
                                                      out var importError),
                        Is.True, importError);

            var sshKey = SshHostKey.GenerateEd25519();
            var pubKey = SshPublicKey.FromHostKey(sshKey, "cs-pause-1").ToAuthorizedKeyLine();

            var created = await admin.PostAsync("api/v1/logServer/uploaders",
                                                new StringContent(new JObject(
                                                    new JProperty("id",               "CS-PAUSE-1"),
                                                    new JProperty("name",             "Pausable Charger"),
                                                    new JProperty("sshKey",           pubKey),
                                                    new JProperty("allowedStations",  new JArray("CS-PAUSE-1", "CS-PAUSE-2"))
                                                ).ToString(), Encoding.UTF8, "application/json"));
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), await created.Content.ReadAsStringAsync());

            var password = JObject.Parse(await created.Content.ReadAsStringAsync())["password"]!.Value<String>()!;

            using var basicClient = HttpsUploadClient(logServer, null, "CS-PAUSE-1", password);
            using var mtlsClient  = HttpsUploadClient(logServer, mtlsCert);

            // 1. Before pausing: HTTP Basic Auth (warms the BasicAuth cache!), mTLS, and an open SFTP session all succeed.
            Assert.That((await basicClient.PutAsync("CS-PAUSE-1/before-http.log", new ByteArrayContent("h1"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That((await mtlsClient. PutAsync("CS-PAUSE-2/before-mtls.log", new ByteArrayContent("m1"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Created));

            await using var openSsh = await SSHClient.Connect("127.0.0.1",
                                                              logServer.SSHPort!.Value,
                                                              new SSHClientOptions {
                                                                  Username       = User_Id.Parse("CS-PAUSE-1"),
                                                                  VerifyHostKey  = _ => true,
                                                                  Credentials    = [ sshKey ]
                                                              });
            await using var openSftp = await openSsh.OpenSFTPClient();
            await openSftp.UploadAsync("/upload/before-sftp.log", "s1"u8.ToArray());

            Assert.That(logServer.Uploads.Count, Is.EqualTo(3));

            // 2. Pause via POST /api/v1/logServer/uploaders/disable.
            var pausedResp = await admin.PostAsync("api/v1/logServer/uploaders/disable",
                                                   new StringContent("""{ "id": "CS-PAUSE-1" }""", Encoding.UTF8, "application/json"));
            Assert.That(pausedResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), await pausedResp.Content.ReadAsStringAsync());

            var pausedJson  = JObject.Parse(await pausedResp.Content.ReadAsStringAsync());
            var uploaderRow = (JObject) pausedJson["uploaders"]![0]!;
            Assert.Multiple(() => {
                Assert.That(uploaderRow["disabled"]!.Value<Boolean>(),            Is.True);
                Assert.That(uploaderRow["allowedStations"]!.Values<String>(),     Is.EqualTo(new[] { "CS-PAUSE-1", "CS-PAUSE-2" }));
                Assert.That(((JArray) uploaderRow["sshKeys"]!).Count,             Is.EqualTo(1));
            });

            // HTTP Basic Auth (even cached), mTLS, the already-open SFTP session, and new SFTP logins are all refused immediately.
            Assert.That((await basicClient.PutAsync("CS-PAUSE-1/while-paused.log", new ByteArrayContent("no"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That((await mtlsClient. PutAsync("CS-PAUSE-1/while-paused.log", new ByteArrayContent("no"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            var activeSftpRefused = false;
            try
            {
                await openSftp.UploadAsync("/upload/while-paused.log", "no"u8.ToArray());
            }
            catch (SftpException sftpProblem)
            {
                activeSftpRefused = sftpProblem.Code == SftpStatusCode.PermissionDenied;
            }
            catch (Exception closedProblem) when (closedProblem is SshChannelClosedException or IOException or ObjectDisposedException)
            {
                // WWCPNode actively closes open SSH/SFTP channels when an account is disabled.
                activeSftpRefused = true;
            }
            Assert.That(activeSftpRefused, Is.True, "already-open SFTP session must be terminated or refused once uploader is paused");

            var newSshRejected = false;
            try
            {
                await using var _ = await SSHClient.Connect("127.0.0.1",
                                                            logServer.SSHPort!.Value,
                                                            new SSHClientOptions {
                                                                Username       = User_Id.Parse("CS-PAUSE-1"),
                                                                VerifyHostKey  = _ => true,
                                                                Credentials    = [ sshKey ]
                                                            });
            }
            catch
            {
                newSshRejected = true;
            }
            Assert.That(newSshRejected, Is.True, "paused uploader must not open new SSH/SFTP sessions");
            Assert.That(logServer.Uploads.Count, Is.EqualTo(3));

            // 3. CLI `uploaders` shows `[paused, ...]` and `uploaders enable CS-PAUSE-1` resumes everything with original credentials & station binding intact.
            var cli          = new LogServerCLI(logServer);
            var uploadersCli = new UploadersCommand(cli);

            var listedWhilePaused = String.Join("\n", await uploadersCli.Execute([ "uploaders" ], CancellationToken.None));
            Assert.That(listedWhilePaused, Does.Contain("[paused, stations: CS-PAUSE-1, CS-PAUSE-2]"));

            var enabledOut = String.Join("\n", await uploadersCli.Execute([ "uploaders", "enable", "CS-PAUSE-1" ], CancellationToken.None));
            Assert.That(enabledOut, Does.Contain("enabled again"));

            Assert.That((await basicClient.PutAsync("CS-PAUSE-2/after-enable-http.log", new ByteArrayContent("h2"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That((await mtlsClient. PutAsync("CS-PAUSE-1/after-enable-mtls.log", new ByteArrayContent("m2"u8.ToArray()))).StatusCode, Is.EqualTo(HttpStatusCode.Created));

            await using (var resumedSsh = await SSHClient.Connect("127.0.0.1",
                                                                  logServer.SSHPort!.Value,
                                                                  new SSHClientOptions {
                                                                      Username       = User_Id.Parse("CS-PAUSE-1"),
                                                                      VerifyHostKey  = _ => true,
                                                                      Credentials    = [ sshKey ]
                                                                  }))
            {
                await using var resumedSftp = await resumedSsh.OpenSFTPClient();
                await resumedSftp.UploadAsync("/upload/CS-PAUSE-2/after-enable-sftp.log", "s2"u8.ToArray());
            }

            Assert.That(logServer.Uploads.Count, Is.EqualTo(6));

        }

    }

}
