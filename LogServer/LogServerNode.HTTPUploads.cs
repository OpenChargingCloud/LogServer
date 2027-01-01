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

using System.Text;
using System.Buffers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.TCP;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.Node.Web;
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.SecureShell;

#endregion

namespace cloud.charging.open.LogServer
{

    /// <summary>
    /// The port that takes uploads by HTTP PUT.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>PUT /&lt;charging station&gt;/&lt;file name&gt;</c> - or
    /// <c>PUT /&lt;file name&gt;</c>, where the charging station is the account
    /// it is uploaded under. The body is the file, as it is; whatever lies
    /// between the first and the last part of a longer path is not read. This
    /// is what a charging station is given as the location of OCPP's GetLog or
    /// GetDiagnostics, with the credentials of its account in it:
    /// <c>http://CS001:password@logs.example.org:8363/CS001/</c>.
    /// </para>
    /// <para>
    /// The body is written to the disk and hashed as it arrives, and never held
    /// in memory: an upload costs one buffer, however large the file.
    /// </para>
    /// <para>
    /// Signed in with HTTP Basic Auth - or an API key, or a session - as an
    /// account that may upload: the "uploader" role. Without credentials only
    /// where the section says "anonymousHTTP": true. Nothing is served on this
    /// port: no page, no API, no file - it takes files and says what it made
    /// of them.
    /// </para>
    /// </remarks>
    public partial class LogServerNode
    {

        #region Data

        /// <summary>
        /// The uploader an upload without credentials is written down as.
        /// </summary>
        public const String  AnonymousUploader  = "anonymous";

        /// <summary>
        /// The name of a file uploaded to "/", which names none.
        /// </summary>
        public const String  UnnamedUpload      = "upload.bin";

        /// <summary>
        /// The realm an HTTP client is asked to sign in to.
        /// </summary>
        public const String  UploadRealm        = "OpenChargingCloud LogServer";

        /// <summary>
        /// How much of an upload is read from the network, and written to the
        /// disk, at once: what one upload costs in memory, however large it is.
        /// </summary>
        private const Int32  StreamBufferSize   = 80 * 1024;

        #endregion


        #region (private) RegisterHTTPUploads(Server)

        private void RegisterHTTPUploads(HTTPServer Server)
        {

            // The directory of the API's log files is the node's own: without
            // one given, Hermod makes it below the program itself, and under
            // systemd the program lies read-only below /opt
            // (ProtectSystem=strict) - "Read-only file system:
            // '/opt/logservercli/default/'", and the log server did not start.
            var api = Server.AddHTTPAPI(
                          HTTPPath.Root,
                          HTTPAPICreator: (server, path) => new HTTPAPI(
                                                                server,
                                                                RootPath:                  path,
                                                                LoggingPath:               AccountsPath,
                                                                RegisterWithinHTTPServer:  false
                                                            )
                      );

            api.AddHandler(HTTPPath.Root,               PutUpload,  HTTPMethod.PUT);
            api.AddHandler(HTTPPath.Root + "{path..}",  PutUpload,  HTTPMethod.PUT);

            // What else is asked of this port is told what it is for.
            foreach (var method in new[] { HTTPMethod.GET, HTTPMethod.HEAD, HTTPMethod.POST, HTTPMethod.PATCH, HTTPMethod.DELETE })
            {
                api.AddHandler(HTTPPath.Root,               OnlyPut,  method);
                api.AddHandler(HTTPPath.Root + "{path..}",  OnlyPut,  method);
            }

        }

        #endregion

        #region (private) ValidateUploadClientCertificate(...)

        /// <summary>
        /// Validate a TLS client certificate presented on the upload port
        /// against the node's active <see cref="CertificateKind.ClientRoot"/>
        /// trust anchors usable for <see cref="LogServerSettings.UploadListener"/>.
        /// </summary>
        private TLSValidationResult ValidateUploadClientCertificate(Object             Sender,
                                                                    X509Certificate2?  Certificate,
                                                                    X509Chain?         Chain,
                                                                    ITCPServer         Server,
                                                                    SslPolicyErrors    PolicyErrors)
        {

            var mode = Settings.ClientCertificates;

            if (mode == UploadClientCertificates.Off)
                return TLSValidationResult.Success();

            if (Certificate is null)
            {

                if (mode == UploadClientCertificates.Allow)
                    return TLSValidationResult.Success();

                Interlocked.Increment(ref httpUploadsRefused);

                Log.Warning("A TLS connection to the upload port was refused: no client certificate was presented (\"clientCertificates\": \"require\").",
                            "logserver", "uploads", "http", "tls", "auth");

                return TLSValidationResult.Failed("A TLS client certificate is required on this upload port.");

            }

            if (Certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(ext => ext.CertificateAuthority))
            {
                return RefuseHandshake(Certificate.Subject, "a CA certificate cannot authenticate an uploader");
            }

            var extendedKeyUsage = Certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();

            if (extendedKeyUsage is { EnhancedKeyUsages.Count: > 0 } &&
                !extendedKeyUsage.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == ClientTrustStore.ClientAuthenticationOID))
            {
                return RefuseHandshake(Certificate.Subject, "the certificate lists extended key usages, and client authentication (1.3.6.1.5.5.7.3.2) is not among them");
            }

            var commonName = CertificateEntry.CommonNameOf(Certificate)?.Trim();

            if (String.IsNullOrEmpty(commonName))
                return RefuseHandshake(Certificate.Subject, "the client certificate carries no Common Name (CN)");

            var loadedAnchors        = new List<(X509Certificate2 Certificate, String Thumbprint, String Label)>();
            var loadedIntermediates  = new List<X509Certificate2>();

            try
            {

                foreach (var entry in Certificates.UsableFor(CertificateKind.ClientRoot, CertificateUsage.Parse(LogServerSettings.UploadListener)))
                    if (Certificates.TryLoad(entry, out var root, out _))
                        loadedAnchors.Add((root, entry.Thumbprint, entry.Label));

                if (loadedAnchors.Count == 0)
                    return RefuseHandshake(Certificate.Subject, "no usable client root certificate is configured in the certificate store");

                foreach (var entry in Certificates.UsableByKind(CertificateKind.TLSIntermediate))
                    if (Certificates.TryLoad(entry, out var intermediate, out _))
                        loadedIntermediates.Add(intermediate);

                using var x509Chain = new X509Chain();

                x509Chain.ChainPolicy.TrustMode                    = X509ChainTrustMode.CustomRootTrust;
                x509Chain.ChainPolicy.RevocationMode               = X509RevocationMode.NoCheck;
                x509Chain.ChainPolicy.RevocationFlag               = X509RevocationFlag.ExcludeRoot;
                x509Chain.ChainPolicy.DisableCertificateDownloads  = true;
                x509Chain.ChainPolicy.VerificationTime             = TimeProvider.GetUtcNow().UtcDateTime;
                x509Chain.ChainPolicy.VerificationTimeIgnored      = false;

                foreach (var anchor in loadedAnchors)
                    x509Chain.ChainPolicy.CustomTrustStore.Add(anchor.Certificate);

                foreach (var intermediate in loadedIntermediates)
                    x509Chain.ChainPolicy.ExtraStore.Add(intermediate);

                if (Chain is not null)
                {
                    x509Chain.ChainPolicy.ExtraStore.AddRange(Chain.ChainPolicy.ExtraStore);
                    foreach (var element in Chain.ChainElements)
                        if (element.Certificate.Thumbprint != Certificate.Thumbprint)
                            x509Chain.ChainPolicy.ExtraStore.Add(element.Certificate);
                }

                Boolean built;

                try
                {
                    built = x509Chain.Build(Certificate);
                }
                catch (Exception problem)
                {
                    return RefuseHandshake(Certificate.Subject, $"the certificate chain could not be built: {problem.Message}");
                }

                // An issuing sub-CA registered as a clientRoot (MayBeIssuingCA)
                // may report PartialChain on Windows when its parent root is
                // absent from CustomTrustStore, even though the chain terminated
                // at an explicitly trusted clientRoot anchor with no other error.
                if (!built &&
                    x509Chain.ChainElements.Count > 1 &&
                    x509Chain.ChainStatus.All(status => status.Status is X509ChainStatusFlags.NoError
                                                                      or X509ChainStatusFlags.PartialChain))
                {
                    var topThumbprint = CertificateEntry.ThumbprintOf(x509Chain.ChainElements[^1].Certificate);
                    if (loadedAnchors.Any(anchor => String.Equals(anchor.Thumbprint, topThumbprint, StringComparison.OrdinalIgnoreCase)))
                        built = true;
                }

                if (!built || x509Chain.ChainElements.Count == 0)
                {
                    var why = x509Chain.ChainStatus.Length > 0
                                  ? String.Join("; ", x509Chain.ChainStatus.Select(status => status.StatusInformation.Trim()).Where(s => s.Length > 0).Distinct())
                                  : "it does not chain to a trusted client root";
                    return RefuseHandshake(Certificate.Subject, why);
                }

                var endThumbprint = CertificateEntry.ThumbprintOf(x509Chain.ChainElements[^1].Certificate);
                var matchedAnchor = loadedAnchors.FirstOrDefault(anchor => String.Equals(anchor.Thumbprint, endThumbprint, StringComparison.OrdinalIgnoreCase));

                if (matchedAnchor.Certificate is null)
                    return RefuseHandshake(Certificate.Subject, "it leads to a certificate authority that is not accepted for uploads");

                Log.Debug($"The upload client certificate of '{commonName}' ({Certificate.Subject}) was accepted through '{matchedAnchor.Label}'.",
                          "logserver", "uploads", "http", "tls", "auth");

                return TLSValidationResult.Success();

            }
            finally
            {
                foreach (var anchor in loadedAnchors)
                    anchor.Certificate.Dispose();
                foreach (var intermediate in loadedIntermediates)
                    intermediate.Dispose();
            }


            TLSValidationResult RefuseHandshake(String Subject, String Reason)
            {

                Interlocked.Increment(ref httpUploadsRefused);

                Log.Warning($"The upload client certificate of '{Subject}' was refused: {Reason}.",
                            "logserver", "uploads", "http", "tls", "auth");

                return TLSValidationResult.Failed(Reason);

            }

        }

        #endregion

        #region (private) PutUpload(Request)

        private Task<HTTPResponse> PutUpload(HTTPRequest Request)
        {

            var settings  = Settings;
            var from      = RemoteOf(Request);

            if (!settings.HTTP)
            {
                Interlocked.Increment(ref httpUploadsRefused);
                return Task.FromResult(Answer(Request, HTTPStatusCode.ServiceUnavailable, "HTTP uploads are currently switched off."));
            }

            #region Who uploads

            String uploader;

            if (settings.ClientCertificates != UploadClientCertificates.Off &&
                Request.ClientCertificate is X509Certificate2 clientCert)
            {

                var cn = CertificateEntry.CommonNameOf(clientCert)?.Trim() ?? "";

                if (cn.Length is 0 or > 200 || cn.Any(Char.IsControl))
                {
                    Interlocked.Increment(ref httpUploadsRefused);
                    return Task.FromResult(Answer(Request, HTTPStatusCode.Forbidden, "The client certificate carries no usable Common Name (CN)."));
                }

                if (User_Id.TryParse(cn, out var certUserId) &&
                    ExtAPI.TryGetUser(certUserId, out var certUser) &&
                    certUser is not null &&
                    (certUser.IsDisabled || !IsAllowed(certUser, [ Permission.Run(LogServerAccess.Upload) ])))
                {

                    Interlocked.Increment(ref httpUploadsRefused);

                    Log.Warning($"'{certUser.Id}' was refused an mTLS HTTP upload to {Request.Path} from {from}: the account is disabled or not in the {LogServerAccess.Uploader.Name} role.",
                                "logserver", "uploads", "http", "tls", "auth");

                    return Task.FromResult(Answer(Request, HTTPStatusCode.Forbidden, $"'{certUser.Id}' may not upload: the account is disabled or not in the {LogServerAccess.Uploader.Name} role."));

                }

                uploader = cn;

            }

            else if (settings.ClientCertificates == UploadClientCertificates.Require)
            {

                Interlocked.Increment(ref httpUploadsRefused);

                Log.Warning($"An HTTP upload to {Request.Path} from {from} was refused: a TLS client certificate is required.",
                            "logserver", "uploads", "http", "tls", "auth");

                return Task.FromResult(Answer(Request, HTTPStatusCode.Forbidden, "A valid TLS client certificate is required on this upload port."));

            }

            else if (ExtAPI.TryGetHTTPUser(Request, out var user) && user is not null)
            {

                if (!IsAllowed(user, [ Permission.Run(LogServerAccess.Upload) ]))
                {

                    Interlocked.Increment(ref httpUploadsRefused);

                    Log.Warning($"'{user.Id}' was refused an HTTP upload to {Request.Path} from {from}: the account is not in the {LogServerAccess.Uploader.Name} role.",
                                "logserver", "uploads", "http", "auth");

                    return Task.FromResult(Answer(Request, HTTPStatusCode.Forbidden, $"'{user.Id}' may not upload: the account is not in the {LogServerAccess.Uploader.Name} role."));

                }

                uploader = user.Id.ToString();

            }

            else if (Request.Authorization is null && settings.AnonymousHTTP)
                uploader = AnonymousUploader;

            else
            {

                Interlocked.Increment(ref httpUploadsRefused);

                if (Request.Authorization is not null)
                    Log.Warning($"An HTTP upload to {Request.Path} from {from} was refused: its credentials open no account.",
                                "logserver", "uploads", "http", "auth");

                return Task.FromResult(
                           new HTTPResponse.Builder(Request) {
                               HTTPStatusCode   = HTTPStatusCode.Unauthorized,
                               WWWAuthenticate  = WWWAuthenticate.Basic(UploadRealm),
                               ContentType      = HTTPContentType.Application.JSON_UTF8,
                               Content          = Encoding.UTF8.GetBytes(new JObject(new JProperty("error", "Sign in with the account of an uploader.")).ToString(Formatting.None)),
                               CacheControl     = "no-store",
                               Connection       = ConnectionType.Close
                           }.AsImmutable
                       );

            }

            #endregion

            #region Which charging station, and which file

            var parts = Request.Path.ToString().
                                Split('/', StringSplitOptions.RemoveEmptyEntries).
                                Select(part => Uri.UnescapeDataString(part).Trim()).
                                Where (part => part.Length > 0).
                                ToArray();

            var chargingStation  = parts.Length >= 2 ? parts[0]  : uploader;
            var fileName         = parts.Length >= 1 ? parts[^1] : UnnamedUpload;

            if (!SftpArea.IsFileName(fileName))
            {
                Interlocked.Increment(ref httpUploadsRefused);
                return Task.FromResult(Answer(Request, HTTPStatusCode.BadRequest, $"'{fileName}' is no name a file can have."));
            }

            if (!IsValidChargingStationName(chargingStation))
            {
                Interlocked.Increment(ref httpUploadsRefused);
                return Task.FromResult(Answer(Request, HTTPStatusCode.BadRequest, "That is no name of a charging station."));
            }

            if (WhyMayNotUploadForStation(uploader, chargingStation) is String stationRefusal)
            {

                Interlocked.Increment(ref httpUploadsRefused);

                Log.Warning($"'{uploader}' was refused an HTTP upload for '{chargingStation}' ({Request.Path}) from {from}: {stationRefusal}",
                            "logserver", "uploads", "http", "auth", "security");

                return Task.FromResult(Answer(Request, HTTPStatusCode.Forbidden, stationRefusal));

            }

            #endregion

            #region Rate limit and pre-flight storage quota

            var rateKey = uploader == AnonymousUploader
                              ? $"ip:{HostOf(from)}"
                              : $"user:{uploader}";

            if (!TryAllowUploadRate(rateKey, out var rateRefusal))
            {

                Interlocked.Increment(ref httpUploadsRefused);

                Log.Warning($"An HTTP upload of '{fileName}' by '{uploader}' from {from} was refused: {rateRefusal}",
                            "logserver", "uploads", "http");

                return Task.FromResult(
                           new HTTPResponse.Builder(Request) {
                               HTTPStatusCode  = HTTPStatusCode.TooManyRequests,
                               ContentType     = HTTPContentType.Application.JSON_UTF8,
                               Content         = Encoding.UTF8.GetBytes(new JObject(new JProperty("error", rateRefusal)).ToString(Formatting.None)),
                               CacheControl    = "no-store",
                               Connection      = ConnectionType.Close
                           }.
                           Set("Retry-After", "60").
                           AsImmutable
                       );

            }

            if (Request.ContentLength is UInt64 declaredLength &&
                declaredLength > 0 &&
                declaredLength <= (UInt64) settings.MaxFileSize &&
                !Uploads.CanAccept(chargingStation, (Int64) declaredLength, FileAlreadyOnVolume: false, out var quotaRefusal))
            {

                Interlocked.Increment(ref httpUploadsRefused);

                Log.Warning($"An HTTP upload of '{fileName}' by '{uploader}' from {from} was refused: {quotaRefusal}",
                            "logserver", "uploads", "http");

                return Task.FromResult(
                           new HTTPResponse.Builder(Request) {
                               HTTPStatusCode  = HTTPStatusCode.InsufficientStorage,
                               ContentType     = HTTPContentType.Application.JSON_UTF8,
                               Content         = Encoding.UTF8.GetBytes(new JObject(new JProperty("error", quotaRefusal)).ToString(Formatting.None)),
                               CacheControl    = "no-store",
                               Connection      = ConnectionType.Close
                           }.AsImmutable
                       );

            }

            #endregion

            return Receive(Request, settings, uploader, chargingStation, fileName, from);

        }

        #endregion

        #region (private) Receive(Request, SettingsSnapshot, Uploader, ChargingStation, FileName, From)

        /// <summary>
        /// The body of the PUT written to the disk and hashed with SHA-256 as
        /// it arrives - never held in memory, however large - and, once its
        /// last byte is there, moved into the store. A body that breaks off,
        /// is too large, exceeds a quota or takes too long leaves nothing behind.
        /// </summary>
        private async Task<HTTPResponse> Receive(HTTPRequest        Request,
                                                 LogServerSettings  SettingsSnapshot,
                                                 String             Uploader,
                                                 String             ChargingStation,
                                                 String             FileName,
                                                 String             From)
        {

            // No body stream: no Content-Length but 0, and no chunks.
            if (Request.HTTPBodyStream is not Stream body)
            {
                Interlocked.Increment(ref httpUploadsRefused);
                return Answer(Request, HTTPStatusCode.BadRequest, "The upload is empty: the body of the PUT is the file.");
            }

            Directory.CreateDirectory(HTTPIncomingDirectory);

            // Below the uploads, and so on the volume of the store: taking it
            // in is a rename, however large it is.
            var part    = Path.Combine(HTTPIncomingDirectory, $"{Guid.NewGuid():N}.part");
            var size    = 0L;
            var buffer  = ArrayPool<Byte>.Shared.Rent(StreamBufferSize);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            try
            {

                #region Write it to the disk and hash it as it arrives

                try
                {

                    await using var file = new FileStream(part,
                                                          FileMode.CreateNew,
                                                          FileAccess.Write,
                                                          FileShare.None,
                                                          StreamBufferSize,
                                                          FileOptions.Asynchronous);

                    Int32 read;

                    while ((read = await body.ReadAsync(buffer.AsMemory(0, StreamBufferSize), Request.CancellationToken)) > 0)
                    {

                        size += read;

                        // Hermod counts as well - a Content-Length too large is
                        // refused before the first byte, chunks as they come -
                        // but what is kept is this log server's to limit.
                        if (size > SettingsSnapshot.MaxFileSize)
                            throw new HTTPBodyTooLargeException((UInt64) size, (UInt64) SettingsSnapshot.MaxFileSize);

                        hash.AppendData(buffer.AsSpan(0, read));

                        await file.WriteAsync(buffer.AsMemory(0, read), Request.CancellationToken);

                    }

                }
                catch (HTTPBodyTooLargeException)
                {

                    Log.Warning($"An HTTP upload of '{FileName}' by '{Uploader}' from {From} was refused: it is larger than the {SizeOf(SettingsSnapshot.MaxFileSize)} this log server takes (\"maxFileSize\").",
                                "logserver", "uploads", "http");

                    return Refused(HTTPStatusCode.RequestEntityTooLarge, $"The file is larger than the {SizeOf(SettingsSnapshot.MaxFileSize)} this log server takes.");

                }
                catch (HTTPReadTimeoutException)
                {

                    Log.Warning($"An HTTP upload of '{FileName}' by '{Uploader}' from {From} was refused: it took longer than the {SettingsSnapshot.HTTPUploadTimeout} an upload may take (\"httpUploadTimeout\"); {SizeOf(size)} had arrived.",
                                "logserver", "uploads", "http");

                    return Refused(HTTPStatusCode.RequestTimeout, $"The upload took longer than the {SettingsSnapshot.HTTPUploadTimeout} an upload may take; {SizeOf(size)} had arrived.");

                }
                catch (Exception problem) when (problem is HTTPIncompleteBodyException or HTTPInvalidChunkException or HTTPChunkMetadataTooLargeException or IOException or OperationCanceledException)
                {

                    Log.Warning($"An HTTP upload of '{FileName}' by '{Uploader}' from {From} broke off after {SizeOf(size)}: {problem.Message}",
                                "logserver", "uploads", "http");

                    return Refused(HTTPStatusCode.BadRequest, $"The upload broke off after {SizeOf(size)}: {problem.Message}");

                }

                if (size == 0)
                    return Refused(HTTPStatusCode.BadRequest, "The upload is empty: the body of the PUT is the file.");

                var sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());

                #endregion

                #region ...and into the store

                try
                {

                    var upload = Uploads.KeepFile(part,
                                                  UploadProtocol.HTTP,
                                                  Uploader,
                                                  ChargingStation,
                                                  FileName,
                                                  From,
                                                  Request.ContentType?.ToString(),
                                                  Request.UserAgent,
                                                  KnownSize:    size,
                                                  KnownSHA256:  sha256);

                    Log.Notice($"'{Uploader}' uploaded '{upload.FileName}' of '{upload.ChargingStation}' by HTTP from {From}: {SizeOf(upload.Size)}, kept as upload {upload.Id}.",
                               "logserver", "uploads", "http");

                    return new HTTPResponse.Builder(Request) {
                               HTTPStatusCode  = HTTPStatusCode.Created,
                               ContentType     = HTTPContentType.Application.JSON_UTF8,
                               Content         = Encoding.UTF8.GetBytes(upload.ToJSON().ToString(Formatting.None)),
                               CacheControl    = "no-store"
                           }.AsImmutable;

                }
                catch (UploadQuotaExceededException quotaProblem)
                {

                    Log.Warning($"An HTTP upload of '{FileName}' by '{Uploader}' from {From} was refused: {quotaProblem.Message}",
                                "logserver", "uploads", "http");

                    return Refused(HTTPStatusCode.InsufficientStorage, quotaProblem.Message);

                }
                catch (Exception problem)
                {

                    Log.Error($"What '{Uploader}' uploaded by HTTP as '{FileName}' could not be kept: {problem.Message}",
                              "logserver", "uploads", "http");

                    return Answer(Request, HTTPStatusCode.InternalServerError, "The file could not be kept. The log of the log server says why.");

                }

                #endregion

            }
            finally
            {

                ArrayPool<Byte>.Shared.Return(buffer);

                // Taken into the store, it is no longer there; otherwise it is
                // what an upload that was refused or broke off left.
                try
                {
                    if (File.Exists(part))
                        File.Delete(part);
                }
                catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
                {
                    Log.Warning($"What an HTTP upload left in '{part}' could not be taken away: {problem.Message}", "logserver", "uploads", "http");
                }

            }


            HTTPResponse Refused(HTTPStatusCode Status, String Error)
            {
                Interlocked.Increment(ref httpUploadsRefused);
                return Answer(Request, Status, Error);
            }

        }

        #endregion

        #region (private) RemoteOf(Request) / HostOf(Remote)

        /// <summary>
        /// Who sent the request, as the node says it - behind a trusted proxy,
        /// the client the proxy names - with an IPv4 client that reached a
        /// socket of both families written as the IPv4 address it is, and not
        /// as "[0000:...:ffff:7f00:0001]".
        /// </summary>
        private String RemoteOf(HTTPRequest Request)

            => Unmapped(ClientOf(Request));

        private static String HostOf(String Remote)
        {

            if (Remote.StartsWith('[') && Remote.IndexOf(']') is Int32 close and > 1)
                return Remote[1..close];

            var colon = Remote.LastIndexOf(':');

            return colon > 0 && !Remote[..colon].Contains(':')
                       ? Remote[..colon]
                       : Remote;

        }

        #endregion

        #region (static) Unmapped(Socket)

        /// <summary>
        /// A socket as Hermod writes it - "[0000:0000:0000:0000:0000:ffff:c000:020a]:50832" -
        /// with an IPv4 address mapped into IPv6 written as the IPv4 address it
        /// is: "192.0.2.10:50832". Everything else as it is.
        /// </summary>
        public static String Unmapped(String Socket)
        {

            var match = System.Text.RegularExpressions.Regex.Match(Socket, @"^\[([0-9A-Fa-f:.]+)\]:(\d+)(.*)$");

            return match.Success &&
                   System.Net.IPAddress.TryParse(match.Groups[1].Value, out var address) &&
                   address.IsIPv4MappedToIPv6
                       ? $"{address.MapToIPv4()}:{match.Groups[2].Value}{match.Groups[3].Value}"
                       : Socket;

        }

        #endregion

        #region (private) OnlyPut(Request)

        private Task<HTTPResponse> OnlyPut(HTTPRequest Request)

            => Task.FromResult(
                   new HTTPResponse.Builder(Request) {
                       HTTPStatusCode  = HTTPStatusCode.MethodNotAllowed,
                       Allow           = [ HTTPMethod.PUT ],
                       ContentType     = HTTPContentType.Application.JSON_UTF8,
                       Content         = Encoding.UTF8.GetBytes(new JObject(new JProperty("error", "This port takes log files by PUT /<charging station>/<file name>, and nothing else.")).ToString(Formatting.None)),
                       CacheControl    = "no-store"
                   }.AsImmutable
               );

        #endregion

        #region (private static) Answer(Request, Status, Error)

        private static HTTPResponse Answer(HTTPRequest     Request,
                                           HTTPStatusCode  Status,
                                           String          Error)

            => new HTTPResponse.Builder(Request) {
                   HTTPStatusCode  = Status,
                   ContentType     = HTTPContentType.Application.JSON_UTF8,
                   Content         = Encoding.UTF8.GetBytes(new JObject(new JProperty("error", Error)).ToString(Formatting.None)),
                   CacheControl    = "no-store"
               }.AsImmutable;

        #endregion

    }

}
