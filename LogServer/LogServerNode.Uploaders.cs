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

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.Mail;

using cloud.charging.open.protocols.WWCP.Node.SecureShell;

#endregion

namespace cloud.charging.open.LogServer
{

    /// <summary>
    /// What a change of the uploaders came to.
    /// </summary>
    public enum UploaderChangeOutcome
    {

        /// <summary>Made, given a new password, or no longer let upload.</summary>
        Changed,

        /// <summary>What was asked for cannot be: a name that is none, one that is taken.</summary>
        Refused,

        /// <summary>There is no uploader of that name.</summary>
        NotFound,

        /// <summary>The accounts refused to write it.</summary>
        NotSaved

    }


    /// <summary>
    /// What a change of the uploaders came to, what it said, and the password
    /// of an account that was made or given a new one - shown once, and
    /// never written down.
    /// </summary>
    public sealed record UploaderChange(UploaderChangeOutcome  Outcome,
                                        String                 Said,
                                        String?                Uploader  = null,
                                        String?                Password  = null);


    /// <summary>
    /// Which charging stations an uploader may upload log files for: its own
    /// charging station alone by default, an explicit list of charging
    /// stations, or any charging station (for a multi-station back end).
    /// </summary>
    /// <param name="AnyStation">Whether the uploader may upload in the name of any charging station.</param>
    /// <param name="AllowedStations">The charging stations the uploader may upload for when <paramref name="AnyStation"/> is false; empty means only its own charging station (matching the uploader's identification).</param>
    public sealed record UploaderStationScope(Boolean                 AnyStation       = false,
                                              IReadOnlyList<String>?  AllowedStations  = null)
    {

        /// <summary>
        /// Bound to its own charging station alone.
        /// </summary>
        public static readonly UploaderStationScope OwnStation = new (false, []);

        /// <summary>
        /// The explicitly allowed charging stations (empty when
        /// <see cref="AnyStation"/> is true or when bound to its own station).
        /// </summary>
        public IReadOnlyList<String> Stations
            => AllowedStations ?? [];

        /// <summary>
        /// Whether this scope is the default single-station binding.
        /// </summary>
        public Boolean IsDefault
            => !AnyStation && Stations.Count == 0;

    }


    /// <summary>
    /// The accounts files are uploaded under: accounts of the node, in the
    /// "uploader" role.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One a charging station, as a rule, named as the station is - so that
    /// what it uploads over SFTP or HTTP is bound to its own charging station
    /// by default; or one a back end that uploads in the name of several
    /// charging stations once explicitly granted those stations (or any
    /// station).
    /// </para>
    /// <para>
    /// The password of an uploader is made up here and shown once, as the
    /// node's first account's is: what the accounts keep is its hash. Over
    /// SFTP an uploader may sign in with it where the "ssh" section says
    /// "passwords": true, and with a public key of its own in every case -
    /// given to it as to any account, with 'sshKeys'.
    /// </para>
    /// <para>
    /// An uploader that is taken away keeps its account, and with it what
    /// was uploaded under it: it is only no longer in the role, and so may
    /// upload no more.
    /// </para>
    /// </remarks>
    public partial class LogServerNode
    {

        #region Data

        /// <summary>
        /// The file in <see cref="WWCP.Node.WWCPNode.AccountsPath"/> that keeps
        /// per-uploader multi-station bindings between starts.
        /// </summary>
        public const  String  UploaderStationsFileName    = "uploader-stations.json";

        private const String  UploaderPasswordCharacters  = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz123456789";

        private const Int32   UploaderPasswordLength      = 24;

        private readonly Lock                                      uploaderStationsLock   = new ();
        private readonly Dictionary<String, UploaderStationScope>  uploaderStationScopes  = new (StringComparer.OrdinalIgnoreCase);

        #endregion


        #region UploaderAccounts

        /// <summary>
        /// Every account in the uploader role.
        /// </summary>
        public IReadOnlyList<IUser> UploaderAccounts

            => [.. ExtAPI.Users.Where  (IsUploader).
                                OrderBy(user => user.Id.ToString(), StringComparer.OrdinalIgnoreCase)];

        #endregion

        #region IsUploader(User)

        /// <summary>
        /// Whether the given account is in the uploader role.
        /// </summary>
        public Boolean IsUploader(IUser User)

            => RolesOf(User).Any(role => role.Name == LogServerAccess.Uploader.Name);

        #endregion

        #region Station bindings (GetUploaderStationScope / WhyMayNotUploadForStation / SetUploaderStations)

        private String UploaderStationsFilePath
            => Path.Combine(AccountsPath, UploaderStationsFileName);

        /// <summary>
        /// Whether the given text is a valid charging station folder/identifier.
        /// </summary>
        public static Boolean IsValidChargingStationName(String? Name)

            => SftpArea.IsSubfolderName(Name) &&
               !String.Equals(Name, SftpIncoming, StringComparison.OrdinalIgnoreCase) &&
               !String.Equals(Name, HTTPIncoming, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The charging-station scope configured for the given uploader
        /// (<see cref="UploaderStationScope.OwnStation"/> by default).
        /// </summary>
        public UploaderStationScope GetUploaderStationScope(String UploaderId)
        {

            if (String.IsNullOrWhiteSpace(UploaderId))
                return UploaderStationScope.OwnStation;

            lock (uploaderStationsLock)
                return uploaderStationScopes.TryGetValue(UploaderId.Trim(), out var scope)
                           ? scope
                           : UploaderStationScope.OwnStation;

        }

        /// <summary>
        /// Why the given uploader may not upload log files in the name of
        /// <paramref name="ChargingStation"/>, or null when it may.
        /// </summary>
        public String? WhyMayNotUploadForStation(String  Uploader,
                                                 String  ChargingStation)
        {

            if (String.Equals(Uploader, AnonymousUploader, StringComparison.Ordinal))
                return null;

            var scope = GetUploaderStationScope(Uploader);

            if (scope.AnyStation)
                return null;

            if (scope.Stations.Count > 0)
            {
                return scope.Stations.Any(allowed => String.Equals(allowed, ChargingStation, StringComparison.OrdinalIgnoreCase))
                           ? null
                           : $"'{Uploader}' may upload only for {String.Join(", ", scope.Stations.Select(s => $"'{s}'"))}, not for '{ChargingStation}'.";
            }

            return String.Equals(Uploader, ChargingStation, StringComparison.OrdinalIgnoreCase)
                       ? null
                       : $"'{Uploader}' is bound to its own charging station and may not upload for '{ChargingStation}'.";

        }

        /// <summary>
        /// Configure which charging stations an uploader may upload log files for.
        /// </summary>
        public Task<UploaderChange> SetUploaderStations(String                Id,
                                                        Boolean               AnyStation,
                                                        IEnumerable<String>?  AllowedStations,
                                                        String                By)
        {

            if (!TryGetUploader(Id, out var user, out var notFound))
                return Task.FromResult(notFound);

            if (!TryBuildUploaderStationScope(AnyStation, AllowedStations, out var scope, out var refused))
                return Task.FromResult(new UploaderChange(UploaderChangeOutcome.Refused, refused));

            var uploaderId = user.Id.ToString();

            lock (uploaderStationsLock)
            {

                uploaderStationScopes.TryGetValue(uploaderId, out var previous);

                if (scope.IsDefault)
                    uploaderStationScopes.Remove(uploaderId);
                else
                    uploaderStationScopes[uploaderId] = scope;

                if (!TrySaveUploaderStationScopesLocked(out var saveError))
                {
                    if (previous is null || previous.IsDefault)
                        uploaderStationScopes.Remove(uploaderId);
                    else
                        uploaderStationScopes[uploaderId] = previous;

                    return Task.FromResult(new UploaderChange(UploaderChangeOutcome.NotSaved, saveError));
                }

            }

            var description = DescribeStationScope(uploaderId, scope);

            Log.Notice($"'{By}' set the station binding of the uploader '{uploaderId}' to {description}.",
                       "logserver", "uploaders", "auth", "security");

            return Task.FromResult(new UploaderChange(UploaderChangeOutcome.Changed,
                                                      $"'{uploaderId}' may upload for {description} from now on.",
                                                      uploaderId));

        }

        private static Boolean TryBuildUploaderStationScope(Boolean               AnyStation,
                                                            IEnumerable<String>?  AllowedStations,
                                                            out UploaderStationScope  Scope,
                                                            out String                Refusal)
        {

            if (AnyStation)
            {
                Scope    = new UploaderStationScope(true, []);
                Refusal  = "";
                return true;
            }

            var normalized = new List<String>();
            var seen       = new HashSet<String>(StringComparer.OrdinalIgnoreCase);

            if (AllowedStations is not null)
            {
                foreach (var raw in AllowedStations)
                {

                    var trimmed = raw?.Trim() ?? "";

                    if (!IsValidChargingStationName(trimmed))
                    {
                        Scope    = UploaderStationScope.OwnStation;
                        Refusal  = $"'{raw}' is no valid charging station name.";
                        return false;
                    }

                    if (seen.Add(trimmed))
                        normalized.Add(trimmed);

                }
            }

            Scope    = normalized.Count == 0
                           ? UploaderStationScope.OwnStation
                           : new UploaderStationScope(false, normalized);
            Refusal  = "";
            return true;

        }

        private static String DescribeStationScope(String                UploaderId,
                                                   UploaderStationScope  Scope)

            => Scope.AnyStation
                   ? "any charging station"
                   : Scope.Stations.Count > 0
                         ? String.Join(", ", Scope.Stations.Select(s => $"'{s}'"))
                         : $"its own charging station ('{UploaderId}') alone";

        private void LoadUploaderStationScopes()
        {

            var path = UploaderStationsFilePath;

            lock (uploaderStationsLock)
            {

                uploaderStationScopes.Clear();

                if (!File.Exists(path))
                    return;

                try
                {

                    var root       = JObject.Parse(File.ReadAllText(path));
                    var uploaders  = root["uploaders"] as JObject;

                    if (uploaders is null)
                        return;

                    foreach (var property in uploaders.Properties())
                    {

                        var id = property.Name.Trim();

                        if (id.Length == 0 || property.Value is not JObject entry)
                            continue;

                        var anyStation  = entry["anyStation"]?.Type == JTokenType.Boolean && entry["anyStation"]!.Value<Boolean>();
                        var stations    = (entry["allowedStations"] as JArray)?.
                                              Where (token => token.Type == JTokenType.String).
                                              Select(token => token.Value<String>()!);

                        if (TryBuildUploaderStationScope(anyStation, stations, out var scope, out _) &&
                            !scope.IsDefault)
                        {
                            uploaderStationScopes[id] = scope;
                        }

                    }

                }
                catch (Exception problem)
                {
                    Log.Warning($"Could not read '{path}': {problem.Message}", "logserver", "uploaders", "security");
                }

            }

        }

        private Boolean TrySaveUploaderStationScopesLocked([NotNullWhen(false)] out String? Error)
        {

            var path  = UploaderStationsFilePath;
            var temp  = path + ".tmp";

            try
            {

                Directory.CreateDirectory(AccountsPath);

                var uploaders = new JObject();

                foreach (var (id, scope) in uploaderStationScopes.OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (scope.IsDefault)
                        continue;

                    uploaders[id] = new JObject(
                                        new JProperty("anyStation",       scope.AnyStation),
                                        new JProperty("allowedStations",  new JArray(scope.Stations))
                                    );
                }

                var document = new JObject(new JProperty("uploaders", uploaders));

                File.WriteAllText(temp, document.ToString(Formatting.Indented) + Environment.NewLine);
                File.Move(temp, path, overwrite: true);

                Error = null;
                return true;

            }
            catch (Exception problem)
            {
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch
                { }

                Error = $"The station bindings in '{path}' could not be written: {problem.Message}";
                return false;
            }

        }

        #endregion

        #region UploadersJSON()

        /// <summary>
        /// Every uploader: its name, what it is called, which charging stations
        /// it may upload for, how many uploads it made and when last.
        /// </summary>
        public JArray UploadersJSON()
        {

            var uploaded = Uploads.Uploaders.ToDictionary(one => one.Name, StringComparer.OrdinalIgnoreCase);

            return new JArray(UploaderAccounts.Select(user => {

                       var id     = user.Id.ToString();
                       var scope  = GetUploaderStationScope(id);

                       uploaded.TryGetValue(id, out var made);

                       return new JObject(
                                  new JProperty("id",               id),
                                  new JProperty("name",             user.Name.FirstText()),
                                  new JProperty("disabled",         user.IsDisabled),
                                  new JProperty("anyStation",       scope.AnyStation),
                                  new JProperty("allowedStations",  new JArray(scope.Stations)),
                                  new JProperty("uploads",          made.Uploads),
                                  new JProperty("lastUpload",       made.Uploads > 0 ? made.Last.ToString("o") : null),
                                  new JProperty("sshKeys",          UploaderSSHKeysJSON(user.Id))
                              );

                   }));

        }

        private JArray UploaderSSHKeysJSON(User_Id UserId)

            => new (
                   ExtAPI.GetSSHKeys(UserId).Select(key => new JObject(
                       new JProperty("fingerprint",  key.Fingerprint),
                       new JProperty("algorithm",    key.Key.PublicKey.Algorithm),
                       new JProperty("comment",      key.Key.PublicKey.Comment),
                       new JProperty("label",        key.Label),
                       new JProperty("created",      key.Created.ToString("o")),
                       new JProperty("createdBy",    key.CreatedBy)
                   ))
               );

        #endregion


        #region AddUploader(Id, Name, By, SSHPublicKey = null, ByUserId = null, AnyStation = false, AllowedStations = null)

        /// <summary>
        /// An account more that may upload, with a password made up for it and,
        /// optionally, its first SSH public key(s) and charging-station scope
        /// authorized right away.
        /// </summary>
        /// <param name="Id">The name it signs in with - as a rule the charging station's.</param>
        /// <param name="Name">What it is called, or null for its name.</param>
        /// <param name="By">Who made it, for the log.</param>
        /// <param name="SSHPublicKey">An optional OpenSSH or PuTTY public key (or authorized_keys lines) to authorize for SFTP sign-in.</param>
        /// <param name="ByUserId">The user identification of who made it, when known.</param>
        /// <param name="AnyStation">Whether this uploader may upload in the name of any charging station (for a multi-station back end).</param>
        /// <param name="AllowedStations">The explicit charging stations this uploader may upload for when <paramref name="AnyStation"/> is false; null or empty binds it to its own charging station.</param>
        public async Task<UploaderChange> AddUploader(String                Id,
                                                      String?               Name,
                                                      String                By,
                                                      String?               SSHPublicKey     = null,
                                                      User_Id?              ByUserId         = null,
                                                      Boolean               AnyStation       = false,
                                                      IEnumerable<String>?  AllowedStations  = null)
        {

            if (!TryBuildUploaderStationScope(AnyStation, AllowedStations, out var stationScope, out var scopeRefused))
                return new UploaderChange(UploaderChangeOutcome.Refused, scopeRefused);

            IReadOnlyList<String> sshKeyLines = [];

            if (!String.IsNullOrWhiteSpace(SSHPublicKey))
            {
                if (!AuthorizedKeysStore.TryRead(SSHPublicKey, out var parsedLines, out var keyRefused))
                    return new UploaderChange(UploaderChangeOutcome.Refused, keyRefused);

                if (parsedLines.Count == 0)
                    return new UploaderChange(UploaderChangeOutcome.Refused, "No SSH public key was found in the text given.");

                sshKeyLines = parsedLines;
            }

            if (!User_Id.TryParse(Id.Trim(), out var userId) ||
                userId.ToString().Length is 0 or > 64 ||
                userId.ToString().Any(c => Char.IsWhiteSpace(c) || Char.IsControl(c) || c is '/' or '\\' or ':' or '@'))
            {
                return new UploaderChange(UploaderChangeOutcome.Refused, $"'{Id}' is no name an uploader can sign in with: letters, digits, '-', '_' and '.', without spaces.");
            }

            if (ExtAPI.TryGetUser(userId, out var existing) && existing is not null)
                return new UploaderChange(UploaderChangeOutcome.Refused,
                                          IsUploader(existing)
                                              ? $"'{userId}' is an uploader already. A new password is made with 'password'."
                                              : $"There is an account '{userId}' already, and it is no uploader. Give the uploader another name.");

            // The node's, which its first account was made in. Made only where
            // it is not there: "if not exists" answers with nothing - and not
            // with the one there is - where it is.
            var organizationId = Organization_Id.Parse(Kind.Organization);

            if (!ExtAPI.TryGetOrganization(organizationId, out var organization))
                organization = await ExtAPI.CreateOrganizationIfNotExists(
                                         organizationId,
                                         I18NString.Create(Languages.en, Kind.Organization)
                                     );

            if (organization is not Organization nodeOrganization)
                return new UploaderChange(UploaderChangeOutcome.NotSaved, $"The organization of this {Kind.Name} could not be had, and an account outside one cannot sign in.");

            var password = RandomNumberGenerator.GetString(UploaderPasswordCharacters, UploaderPasswordLength);

            // CreateUser, as the node makes its first account: the password is
            // set from inside it, where the account can already reach the
            // password store; the EULA is accepted at once, since nobody would
            // be there to accept it, and nothing is mailed to anybody.
            var made = await ExtAPI.CreateUser(
                                 userId,
                                 I18NString.Create(Languages.en, String.IsNullOrWhiteSpace(Name) ? userId.ToString() : Name.Trim()),
                                 SimpleEMailAddress.Parse($"{UploadStore.SafePart(userId.ToString())}@localhost"),
                                 User2OrganizationEdgeLabel.IsMember,
                                 nodeOrganization,
                                 Password:                  password,
                                 SkipDefaultNotifications:  true,
                                 SkipNewUserEMail:          true,
                                 SkipNewUserNotifications:  true,
                                 AcceptedEULA:              TimeProvider.GetUtcNow().AddSeconds(-1),
                                 IsAuthenticated:           true
                             );

            if (made is not User user)
                return new UploaderChange(UploaderChangeOutcome.NotSaved, $"The account '{userId}' could not be made.");

            if (!ExtAPI.TryGetUserGroup(UserGroup_Id.Parse(LogServerAccess.Uploader.Name), out var found) ||
                found is not UserGroup group)
            {
                return new UploaderChange(UploaderChangeOutcome.NotSaved, $"There is no group of the {LogServerAccess.Uploader.Name} role to put '{userId}' in.");
            }

            var joined = await ExtAPI.AddUserToUserGroup(user, User2UserGroupEdgeLabel.IsMember, group);

            if (!joined.IsSuccess)
                return new UploaderChange(UploaderChangeOutcome.NotSaved,
                                          $"The account '{userId}' was made, but could not be put in the {LogServerAccess.Uploader.Name} role: {joined.ErrorDescription?.FirstText()}");

            lock (uploaderStationsLock)
            {
                var changedScope = false;

                if (stationScope.IsDefault)
                    changedScope = uploaderStationScopes.Remove(userId.ToString());
                else
                {
                    uploaderStationScopes[userId.ToString()] = stationScope;
                    changedScope = true;
                }

                if (changedScope && !TrySaveUploaderStationScopesLocked(out var saveError))
                    Log.Warning(saveError, "logserver", "uploaders", "security");
            }

            var addedKeys = new List<String>();

            foreach (var line in sshKeyLines)
            {
                var addedKey = await ExtAPI.AddSSHKey(user,
                                                      line,
                                                      CurrentUserId:  ByUserId,
                                                      CreatedBy:      By);
                if (addedKey.Outcome == AddSSHKeyOutcome.Added && addedKey.SSHKey is not null)
                    addedKeys.Add(addedKey.SSHKey.Fingerprint);
            }

            var scopeNote = stationScope.IsDefault
                                ? ""
                                : $" for {DescribeStationScope(userId.ToString(), stationScope)}";

            Log.Notice($"'{By}' made the uploader '{userId}'{scopeNote}" +
                       (addedKeys.Count > 0 ? $" with {addedKeys.Count} SSH key(s) ({String.Join(", ", addedKeys)})" : "") + ".",
                       "logserver", "uploaders", "auth");

            return new UploaderChange(UploaderChangeOutcome.Changed,
                                      addedKeys.Count > 0
                                          ? $"'{userId}' may upload{scopeNote} from now on, and sign in over SFTP with {addedKeys.Count} SSH key(s)."
                                          : $"'{userId}' may upload{scopeNote} from now on.",
                                      userId.ToString(),
                                      password);

        }

        #endregion

        #region NewUploaderPassword(Id, By)

        /// <summary>
        /// A new password for an uploader, made up here: the one before opens
        /// nothing from then on.
        /// </summary>
        public async Task<UploaderChange> NewUploaderPassword(String  Id,
                                                              String  By)
        {

            if (!TryGetUploader(Id, out var user, out var notFound))
                return notFound;

            var password  = RandomNumberGenerator.GetString(UploaderPasswordCharacters, UploaderPasswordLength);

            // The overload of several accounts, which sets a password anew: the
            // one of one account changes it only against the one it has, and
            // whoever gives an uploader a new one has, as a rule, lost it.
            var changed   = await ExtAPI.ChangePassword(new[] { user }, password, SuppressNotifications: true);

            if (changed.Result != CommandResult.Success)
                return new UploaderChange(UploaderChangeOutcome.NotSaved, $"The password of '{user.Id}' could not be changed: {changed.Description.FirstText()}");

            Log.Notice($"'{By}' gave the uploader '{user.Id}' a new password.", "logserver", "uploaders", "auth");

            return new UploaderChange(UploaderChangeOutcome.Changed,
                                      $"'{user.Id}' signs in with a new password from now on; the one before opens nothing.",
                                      user.Id.ToString(),
                                      password);

        }

        #endregion

        #region SetUploaderDisabled(Id, Disabled, By, ByUserId = null)

        /// <summary>
        /// Temporarily pause (<paramref name="Disabled"/> = true) or re-enable
        /// (<paramref name="Disabled"/> = false) an uploader without touching
        /// its password, SSH public keys, role, or charging-station binding.
        /// </summary>
        public async Task<UploaderChange> SetUploaderDisabled(String    Id,
                                                              Boolean   Disabled,
                                                              String    By,
                                                              User_Id?  ByUserId  = null)
        {

            if (!TryGetUploader(Id, out var user, out var notFound))
                return notFound;

            if (Disabled && ByUserId is User_Id actor && user.Id == actor)
                return new UploaderChange(UploaderChangeOutcome.Refused,
                                          "You cannot pause the account you are signed in with.");

            if (Disabled && RolesOf(user).Any(role => role.Name != LogServerAccess.Uploader.Name))
                return new UploaderChange(UploaderChangeOutcome.Refused,
                                          $"'{user.Id}' also holds another role on this {Kind.Name}; only dedicated uploader accounts can be paused here.");

            if (user.IsDisabled == Disabled)
                return new UploaderChange(UploaderChangeOutcome.Changed,
                                          Disabled
                                              ? $"'{user.Id}' is paused already."
                                              : $"'{user.Id}' is enabled already.",
                                          user.Id.ToString());

            var updated = await ExtAPI.UpdateUser(
                                    user,
                                    builder => builder.IsDisabled = Disabled,
                                    SkipUserUpdatedNotifications:  true,
                                    CurrentUserId:                 ByUserId
                                );

            if (updated.Result != CommandResult.Success)
                return new UploaderChange(UploaderChangeOutcome.NotSaved,
                                          $"'{user.Id}' could not be {(Disabled ? "paused" : "enabled")}: {updated.Description.FirstText()}");

            Log.Notice(Disabled
                           ? $"'{By}' paused the uploader '{user.Id}': it may not upload until it is enabled again."
                           : $"'{By}' enabled the uploader '{user.Id}': it may upload again.",
                       "logserver", "uploaders", "auth", "security");

            return new UploaderChange(UploaderChangeOutcome.Changed,
                                      Disabled
                                          ? $"'{user.Id}' is paused now: HTTP, mTLS and SFTP uploads are refused until it is enabled again; its password, SSH keys and station binding are kept."
                                          : $"'{user.Id}' is enabled again and may upload with its existing credentials.",
                                      user.Id.ToString());

        }

        #endregion

        #region RemoveUploader(Id, By)

        /// <summary>
        /// An uploader no longer let upload: its account taken out of the
        /// uploader role. What it uploaded is kept.
        /// </summary>
        public async Task<UploaderChange> RemoveUploader(String  Id,
                                                         String  By)
        {

            if (!TryGetUploader(Id, out var user, out var notFound))
                return notFound;

            if (user is not User account ||
                !ExtAPI.TryGetUserGroup(UserGroup_Id.Parse(LogServerAccess.Uploader.Name), out var found) ||
                found is not UserGroup group)
            {
                return new UploaderChange(UploaderChangeOutcome.NotSaved, $"'{user.Id}' could not be taken out of the {LogServerAccess.Uploader.Name} role.");
            }

            var removed = await ExtAPI.RemoveUserFromUserGroup(account, User2UserGroupEdgeLabel.IsMember, group);

            if (!removed.IsSuccess)
                return new UploaderChange(UploaderChangeOutcome.NotSaved,
                                          $"'{user.Id}' could not be taken out of the {LogServerAccess.Uploader.Name} role: {removed.ErrorDescription?.FirstText()}");

            lock (uploaderStationsLock)
            {
                if (uploaderStationScopes.Remove(user.Id.ToString()) &&
                    !TrySaveUploaderStationScopesLocked(out var saveError))
                {
                    Log.Warning(saveError, "logserver", "uploaders", "security");
                }
            }

            Log.Notice($"'{By}' took the uploader '{user.Id}' away: it may upload no more. What it uploaded is kept.", "logserver", "uploaders", "auth");

            return new UploaderChange(UploaderChangeOutcome.Changed,
                                      $"'{user.Id}' may upload no more. What it uploaded is kept, and its account too, without the {LogServerAccess.Uploader.Name} role.",
                                      user.Id.ToString());

        }

        #endregion

        #region AddUploaderSSHKey(Id, PublicKey, Label, By, ByUserId) / RemoveUploaderSSHKey(Id, Fingerprint, By, ByUserId)

        /// <summary>
        /// Authorize an OpenSSH or RFC 4716 (PuTTY) SSH public key for an
        /// uploader so it can upload over SFTP without enabling SSH passwords.
        /// </summary>
        public async Task<UploaderChange> AddUploaderSSHKey(String    Id,
                                                            String    PublicKey,
                                                            String?   Label,
                                                            String    By,
                                                            User_Id?  ByUserId  = null)
        {

            if (!TryGetUploader(Id, out var user, out var notFound))
                return notFound;

            if (!AuthorizedKeysStore.TryRead(PublicKey, out var lines, out var refused))
                return new UploaderChange(UploaderChangeOutcome.Refused, refused);

            if (lines.Count == 0)
                return new UploaderChange(UploaderChangeOutcome.Refused, "Paste an SSH public key (ssh-ed25519 ..., ssh-rsa ..., ecdsa-sha2-..., or a PuTTY public key).");

            var addedFingerprints    = new List<String>();
            var existingFingerprints = new List<String>();

            foreach (var line in lines)
            {

                var added = await ExtAPI.AddSSHKey(user,
                                                   line,
                                                   Label:          Label,
                                                   CurrentUserId:  ByUserId,
                                                   CreatedBy:      By);

                switch (added.Outcome)
                {

                    case AddSSHKeyOutcome.Added:
                        addedFingerprints.Add(added.SSHKey!.Fingerprint);
                        break;

                    case AddSSHKeyOutcome.AlreadyThere:
                        existingFingerprints.Add(added.SSHKey!.Fingerprint);
                        break;

                    default:
                        return new UploaderChange(UploaderChangeOutcome.Refused, added.Reason ?? "The SSH public key was refused.");

                }

            }

            if (addedFingerprints.Count == 0)
                return new UploaderChange(UploaderChangeOutcome.Refused,
                                          $"'{user.Id}' already has the SSH key {String.Join(", ", existingFingerprints)}.");

            Log.Notice($"'{By}' gave the uploader '{user.Id}' the SSH key(s) {String.Join(", ", addedFingerprints)}.",
                       "logserver", "uploaders", "ssh", "auth");

            return new UploaderChange(UploaderChangeOutcome.Changed,
                                      $"'{user.Id}' signs in over SFTP with {String.Join(", ", addedFingerprints)} now.",
                                      user.Id.ToString());

        }

        /// <summary>
        /// Revoke an SSH public key of an uploader by its fingerprint.
        /// </summary>
        public async Task<UploaderChange> RemoveUploaderSSHKey(String    Id,
                                                               String    Fingerprint,
                                                               String    By,
                                                               User_Id?  ByUserId  = null)
        {

            if (!TryGetUploader(Id, out var user, out var notFound))
                return notFound;

            var fingerprint = Fingerprint.Trim();

            if (!await ExtAPI.RemoveSSHKey(user.Id, fingerprint, CurrentUserId: ByUserId))
                return new UploaderChange(UploaderChangeOutcome.NotFound,
                                          $"'{user.Id}' has no SSH key '{fingerprint}'.");

            Log.Notice($"'{By}' took the SSH key {fingerprint} from the uploader '{user.Id}'.",
                       "logserver", "uploaders", "ssh", "auth");

            return new UploaderChange(UploaderChangeOutcome.Changed,
                                      $"The SSH key {fingerprint} was removed from '{user.Id}'; nobody signs in with it any more.",
                                      user.Id.ToString());

        }

        #endregion

        #region (private) TryGetUploader(Id, out User, out NotFound)

        private Boolean TryGetUploader(String              Id,
                                       out IUser           User,
                                       out UploaderChange  NotFound)
        {

            User      = null!;
            NotFound  = new UploaderChange(UploaderChangeOutcome.NotFound, $"There is no uploader '{Id}'.");

            if (!User_Id.TryParse(Id.Trim(), out var userId) ||
                !ExtAPI.TryGetUser(userId, out var found) ||
                found is null ||
                !IsUploader(found))
            {
                return false;
            }

            User = found;
            return true;

        }

        #endregion

    }

}
