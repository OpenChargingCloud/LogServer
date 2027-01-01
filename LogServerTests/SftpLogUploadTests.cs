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

using System.Security.Cryptography;
using System.Text;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.Mail;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.SFTP;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Client;

using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

#endregion

namespace cloud.charging.open.LogServer.Tests
{

    /// <summary>
    /// End-to-end uploads over SFTP onto a running LogServerNode: direct SFTP
    /// put, two-phase "&lt;name&gt;.part" upload + rename, write-only dropbox
    /// isolation between uploader accounts, SftpByDefault without passing
    /// SSHSettings, and SFTP quota refusal.
    /// </summary>
    [TestFixture]
    public class SftpLogUploadTests
    {

        #region Data

        private String          directory  = "";
        private LogServerNode?  node;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Path.GetTempPath(), "logserver-sftp-" + Guid.NewGuid().ToString("N")[..12]);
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

        #region (private) Started(LogServerSection) / SftpAs(Account)

        private async Task<LogServerNode> Started(JObject? LogServerSection = null)
        {

            var section = LogServerSection ?? new JObject();
            section["http"] = false;

            node = await TestPorts.StartedOnFreshPorts(() => {

                // Note: "sftp" is intentionally omitted from "ssh" to verify
                // that LogServerNode turns SftpByDefault on when a program
                // hands in SSHSettings.
                var config = new JObject(
                                 new JProperty("nts",                          JObject.Parse("""{ "groups": { "legal": { "enabled": false } } }""")),
                                 new JProperty("ssh",                          new JObject(
                                                                                   new JProperty("enabled", true),
                                                                                   new JProperty("port",    TestPorts.Free().ToUInt16())
                                                                               )),
                                 new JProperty(LogServerSettings.SectionName,  section)
                             );

                var configPath = Path.Combine(directory, WWCPConfigFile.DefaultFileName);
                File.WriteAllText(configPath, config.ToString());

                return new LogServerNode(HTTPPort:          TestPorts.Free(),
                                         AccountsPath:      Path.Combine(directory, "accounts"),
                                         ConfigFile:        new WWCPConfigFile(configPath),
                                         CertificatesPath:  Path.Combine(directory, "certificates"),
                                         LogToConsole:      false,
                                         BridgeDebugLog:    false,
                                         SSH:               new cloud.charging.open.protocols.WWCP.Node.SecureShell.SSHSettings());

            });

            return node;

        }

        private async Task<(SSHClient Client, SFTPClient Sftp)> SftpAs(String Account)
        {

            var key    = SshHostKey.GenerateEd25519();
            var added  = await node!.AuthorizeSSHKey(User_Id.Parse(Account), SshPublicKey.FromHostKey(key).ToAuthorizedKeyLine());

            Assert.That(added.IsAdded, Is.True, added.Reason);

            var client = await SSHClient.Connect("127.0.0.1",
                                                 node.SSHPort!.Value,
                                                 new SSHClientOptions {
                                                     Username       = User_Id.Parse(Account),
                                                     VerifyHostKey  = blob => node.SSHHostKey == $"ssh-ed25519 {SshFingerprint.Sha256(blob)}",
                                                     Credentials    = [ key ]
                                                 });

            return (client, await client.OpenSFTPClient());

        }

        private static async Task<SftpStatusCode?> RefusedCode(Func<Task> Action)
        {
            try
            {
                await Action();
                return null;
            }
            catch (SftpException e)
            {
                return e.Code;
            }
        }

        #endregion


        [Test]
        public async Task DirectAndPartRenamedUploadsOverSftp_AreKeptInTheStore()
        {

            var logServer = await Started();
            var made      = await logServer.AddUploader("CS001", "Yard charger", "test");

            Assert.Multiple(() => {
                Assert.That(made.Outcome,          Is.EqualTo(UploaderChangeOutcome.Changed));
                Assert.That(logServer.SFTPEnabled, Is.True, "SFTP is served by default on a LogServerNode");
            });

            var (client, sftp) = await SftpAs("CS001");
            await using var _  = client;
            await using var __ = sftp;

            var directBytes = Encoding.UTF8.GetBytes("2026-12-13T01:00:00Z direct sftp upload\n");
            await sftp.UploadAsync("/upload/direct.log", directBytes);

            Assert.That(logServer.Uploads.Count, Is.EqualTo(1));

            var partBytes = Encoding.UTF8.GetBytes("2026-12-13T01:01:00Z staged .part upload\n");
            await sftp.UploadAsync("/upload/diagnostics.log.part", partBytes);

            Assert.That(logServer.Uploads.Count, Is.EqualTo(1), "a .part upload is held until its uploader renames it");

            await sftp.PosixRenameAsync("/upload/diagnostics.log.part", "/upload/diagnostics.log");

            Assert.That(logServer.Uploads.Count, Is.EqualTo(2));

            var all = logServer.Uploads.All;

            Assert.Multiple(() => {
                Assert.That(all[0].Protocol,                          Is.EqualTo(UploadProtocol.SFTP));
                Assert.That(all[0].Uploader,                          Is.EqualTo("CS001"));
                Assert.That(all[0].ChargingStation,                   Is.EqualTo("CS001"));
                Assert.That(all[0].FileName,                          Is.EqualTo("direct.log"));
                Assert.That(all[0].SHA256,                            Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(directBytes))));

                Assert.That(all[1].FileName,                          Is.EqualTo("diagnostics.log"));
                Assert.That(File.ReadAllBytes(logServer.Uploads.FileOf(all[1])), Is.EqualTo(partBytes));
                Assert.That(Directory.GetFiles(logServer.SftpArea!.Directory),   Is.Empty, "the incoming area is empty once taken in");
            });

        }

        [Test]
        public async Task AnUploaderCannotListOrReadAnotherStationsStagedPartFile_WhileSessionHoldsPartPrivately()
        {

            var logServer = await Started();

            await logServer.AddUploader("CS001", null, "test");
            await logServer.AddUploader("CS002", null, "test");

            Assert.That(logServer.ExtAPI.TryGetOrganization(Organization_Id.Parse(logServer.Kind.Organization), out var org) && org is Organization, Is.True);
            var opUser = await logServer.ExtAPI.CreateUser(User_Id.Parse("operator1"),
                                                           I18NString.Create(Languages.en, "Operator"),
                                                           SimpleEMailAddress.Parse("operator1@localhost"),
                                                           User2OrganizationEdgeLabel.IsMember,
                                                           (Organization) org!,
                                                           Password:                  "Operator-Test-1",
                                                           SkipDefaultNotifications:  true,
                                                           SkipNewUserEMail:          true,
                                                           SkipNewUserNotifications:  true,
                                                           AcceptedEULA:              DateTimeOffset.UtcNow.AddSeconds(-1),
                                                           IsAuthenticated:           true);
            Assert.That(logServer.ExtAPI.TryGetUserGroup(UserGroup_Id.Parse(LogServerAccess.Operator.Name), out var opGroup) && opGroup is UserGroup, Is.True);
            await logServer.ExtAPI.AddUserToUserGroup((User) opUser!, User2UserGroupEdgeLabel.IsMember, (UserGroup) opGroup!);

            var (c1, sftp1) = await SftpAs("CS001");
            await using var _1  = c1;
            await using var __1 = sftp1;

            await sftp1.UploadAsync("/upload/secret.log.part", "confidential station log"u8.ToArray());
            var ownStat = await sftp1.StatAsync("/upload/secret.log.part");

            var (c2, sftp2) = await SftpAs("CS002");
            await using var _2  = c2;
            await using var __2 = sftp2;

            Directory.CreateDirectory(logServer.SftpArea!.Directory);
            File.WriteAllText(Path.Combine(logServer.SftpArea.Directory, "staged.log"), "on-disk staged content");

            var listRefused = await RefusedCode(async () => await sftp2.ListDirectoryAsync("/upload"));
            var readRefused = await RefusedCode(async () => await sftp2.DownloadAsync("/upload/staged.log"));
            var otherStat   = await RefusedCode(async () => await sftp2.StatAsync("/upload/secret.log.part"));

            var (cOp, sftpOp) = await SftpAs("operator1");
            await using var _3  = cOp;
            await using var __3 = sftpOp;

            var operatorListed = (await sftpOp.ListDirectoryAsync("/upload")).Select(e => e.Name).ToList();

            Assert.Multiple(() => {
                Assert.That(ownStat.Size,   Is.EqualTo(24), "the uploading session sees its own held .part file via STAT");
                Assert.That(listRefused,    Is.EqualTo(SftpStatusCode.PermissionDenied), "an uploader puts files and sees nothing");
                Assert.That(readRefused,    Is.EqualTo(SftpStatusCode.PermissionDenied), "an uploader cannot read any file in /upload");
                Assert.That(otherStat,      Is.EqualTo(SftpStatusCode.NoSuchFile), "another uploader's session never sees CS001's private .part file");
                Assert.That(operatorListed, Does.Contain("staged.log"), "an operator with uploads:read may list /upload");
                Assert.That(operatorListed, Does.Not.Contain("secret.log.part"), ".part uploads stay isolated inside their SFTP session until renamed");
            });

        }

        [Test]
        public async Task ConcurrentPartUploadsOfSameName_AreIsolatedPerSession_AndDiscardedOnDisconnect()
        {

            var logServer = await Started();
            await logServer.AddUploader("CS001", null, "test");
            await logServer.AddUploader("CS002", null, "test");

            var payload1 = Encoding.UTF8.GetBytes("session-1-diagnostics-payload");
            var payload2 = Encoding.UTF8.GetBytes("session-2-diagnostics-payload-longer");
            var dropped  = Encoding.UTF8.GetBytes("abandoned-session-payload");

            // An abandoned session uploads diagnostics.log.part and disconnects without renaming.
            {
                var (cDropped, sftpDropped) = await SftpAs("CS001");
                await using var _d1 = cDropped;
                await using var _d2 = sftpDropped;
                await sftpDropped.UploadAsync("/upload/diagnostics.log.part", dropped);
            }

            // Two active sessions upload the exact same "/upload/diagnostics.log.part" concurrently.
            var (c1, sftp1) = await SftpAs("CS001");
            await using var _1  = c1;
            await using var __1 = sftp1;

            var (c2, sftp2) = await SftpAs("CS002");
            await using var _2  = c2;
            await using var __2 = sftp2;

            await sftp1.UploadAsync("/upload/diagnostics.log.part", payload1);
            await sftp2.UploadAsync("/upload/diagnostics.log.part", payload2);

            await sftp2.PosixRenameAsync("/upload/diagnostics.log.part", "/upload/diagnostics.log");
            await sftp1.PosixRenameAsync("/upload/diagnostics.log.part", "/upload/diagnostics.log");

            var all = logServer.Uploads.All;

            Assert.Multiple(() => {
                Assert.That(all,                                                 Has.Count.EqualTo(2));
                Assert.That(all[0].ChargingStation,                              Is.EqualTo("CS002"));
                Assert.That(File.ReadAllBytes(logServer.Uploads.FileOf(all[0])), Is.EqualTo(payload2));
                Assert.That(all[1].ChargingStation,                              Is.EqualTo("CS001"));
                Assert.That(File.ReadAllBytes(logServer.Uploads.FileOf(all[1])), Is.EqualTo(payload1));
                Assert.That(Directory.GetFiles(logServer.SftpArea!.Directory),   Is.Empty, "no .sftp-upload-* or .part files left behind");
            });

        }

        [Test]
        public async Task SubfolderUploadsOverSftp_AttributeChargingStationFromSubfolder_EnforceStationBinding_AndCleanStagingFolder()
        {

            var logServer = await Started();
            await logServer.AddUploader("CS001",       "Single charger", "test");
            await logServer.AddUploader("backend-hub", "Fleet backend",  "test", AnyStation: true);

            // 1. Single-station uploader CS001 may upload for CS001, but is refused PermissionDenied for CS002.
            var (csClient, csSftp) = await SftpAs("CS001");
            await using (csClient)
            await using (csSftp)
            {

                var refusedMkdir  = await RefusedCode(async () => await csSftp.MakeDirectoryAsync("/upload/CS002"));
                var refusedDirect = await RefusedCode(async () => await csSftp.UploadAsync("/upload/CS002/spoof.log", "spoof"u8.ToArray()));
                var refusedPart   = await RefusedCode(async () => await csSftp.UploadAsync("/upload/CS002/spoof.log.part", "spoof"u8.ToArray()));

                Assert.Multiple(() => {
                    Assert.That(refusedMkdir,              Is.EqualTo(SftpStatusCode.PermissionDenied));
                    Assert.That(refusedDirect,             Is.EqualTo(SftpStatusCode.PermissionDenied));
                    Assert.That(refusedPart,               Is.EqualTo(SftpStatusCode.PermissionDenied));
                    Assert.That(logServer.SFTPUploadsRefused, Is.EqualTo(3));
                });

                await csSftp.UploadAsync("/upload/cs001/own.log", "own subfolder\n"u8.ToArray());

            }

            var (client, sftp) = await SftpAs("backend-hub");
            await using var _  = client;
            await using var __ = sftp;

            var bytesA = Encoding.UTF8.GetBytes("station A crash dump\n");
            var bytesB = Encoding.UTF8.GetBytes("station B ocpp log\n");

            // Style 1: explicit MKDIR /upload/CS-A + direct upload.
            await sftp.MakeDirectoryAsync("/upload/CS-A");
            var folderStat = await sftp.StatAsync("/upload/CS-A");
            Assert.That(folderStat.IsDirectory, Is.True);

            await sftp.UploadAsync("/upload/CS-A/crash.log", bytesA);

            // Style 2: without MKDIR, straight two-phase .part upload + rename in /upload/CS-B/.
            await sftp.UploadAsync("/upload/CS-B/ocpp.log.part", bytesB);
            await sftp.PosixRenameAsync("/upload/CS-B/ocpp.log.part", "/upload/CS-B/ocpp.log");

            var all = logServer.Uploads.All;

            Assert.Multiple(() => {
                Assert.That(all,                                                    Has.Count.EqualTo(3));
                Assert.That(all[0].Uploader,                                        Is.EqualTo("CS001"));
                Assert.That(all[0].ChargingStation,                                 Is.EqualTo("cs001"));

                Assert.That(all[1].Uploader,                                        Is.EqualTo("backend-hub"));
                Assert.That(all[1].ChargingStation,                                 Is.EqualTo("CS-A"));
                Assert.That(all[1].FileName,                                        Is.EqualTo("crash.log"));
                Assert.That(File.ReadAllBytes(logServer.Uploads.FileOf(all[1])),    Is.EqualTo(bytesA));

                Assert.That(all[2].Uploader,                                        Is.EqualTo("backend-hub"));
                Assert.That(all[2].ChargingStation,                                 Is.EqualTo("CS-B"));
                Assert.That(all[2].FileName,                                        Is.EqualTo("ocpp.log"));
                Assert.That(File.ReadAllBytes(logServer.Uploads.FileOf(all[2])),    Is.EqualTo(bytesB));

                Assert.That(Directory.GetFileSystemEntries(logServer.SftpArea!.Directory), Is.Empty, "staging subfolders are cleaned up once taken in");
            });

        }

        [Test]
        public async Task SftpUploadExceedingTotalQuota_IsRefused()
        {

            var logServer = await Started(new JObject(new JProperty("maxTotalSize", 32)));
            await logServer.AddUploader("CS001", null, "test");

            var (client, sftp) = await SftpAs("CS001");
            await using var _  = client;
            await using var __ = sftp;

            await sftp.UploadAsync("/upload/fits.log", new Byte[20]);

            var refused = await RefusedCode(async () => await sftp.UploadAsync("/upload/overflows.log", new Byte[20]));

            Assert.Multiple(() => {
                Assert.That(refused,                      Is.EqualTo(SftpStatusCode.Failure));
                Assert.That(logServer.Uploads.Count,      Is.EqualTo(1));
                Assert.That(logServer.SFTPUploadsRefused, Is.EqualTo(1));
            });

        }

    }

}
