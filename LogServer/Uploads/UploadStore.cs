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
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

#endregion

namespace cloud.charging.open.LogServer
{

    /// <summary>
    /// Which uploads a query asks for, and in which order.
    /// </summary>
    /// <param name="Uploader">Only those of this account, or of every one where null.</param>
    /// <param name="ChargingStation">Only those of this charging station, or of every one where null.</param>
    /// <param name="Search">Case-insensitive substring matched against file name, charging station, uploader, SHA-256, remote address, protocol or upload number.</param>
    /// <param name="Since">Only those kept at or after this time.</param>
    /// <param name="Until">Only those kept before this time.</param>
    /// <param name="Newest">The newest first, or the oldest.</param>
    /// <param name="Skip">How many of those to leave out, from the first in that order.</param>
    /// <param name="Take">How many to bring back at most.</param>
    public sealed record UploadQuery(String?          Uploader         = null,
                                     String?          ChargingStation  = null,
                                     String?          Search           = null,
                                     DateTimeOffset?  Since            = null,
                                     DateTimeOffset?  Until            = null,
                                     Boolean          Newest           = true,
                                     Int32            Skip             = 0,
                                     Int32            Take             = UploadStore.DefaultPageSize);


    /// <summary>
    /// The storage limits and retention rules of an <see cref="UploadStore"/>.
    /// </summary>
    /// <param name="MaxTotalSize">The most bytes kept across all uploads, or null.</param>
    /// <param name="MaxUploads">The most uploads kept in all, or null.</param>
    /// <param name="MaxStationSize">The most bytes kept for a single charging station, or null.</param>
    /// <param name="MaxUploadsPerStation">The most uploads kept for a single charging station, or null.</param>
    /// <param name="RetentionDays">How many days an upload is kept before expiring, or null.</param>
    /// <param name="MinFreeSpace">The least free bytes that must remain on the volume after an upload, or null.</param>
    /// <param name="EvictOldest">Whether reaching a quota evicts the oldest upload(s) instead of refusing.</param>
    public sealed record UploadQuota(Int64?   MaxTotalSize          = null,
                                     Int32?   MaxUploads            = null,
                                     Int64?   MaxStationSize        = null,
                                     Int32?   MaxUploadsPerStation  = null,
                                     Int32?   RetentionDays         = null,
                                     Int64?   MinFreeSpace          = null,
                                     Boolean  EvictOldest           = false)
    {

        /// <summary>
        /// The quota configured by the given <see cref="LogServerSettings"/>.
        /// </summary>
        public static UploadQuota FromSettings(LogServerSettings Settings)

            => new (MaxTotalSize:          Settings.MaxTotalSize,
                    MaxUploads:            Settings.MaxUploads,
                    MaxStationSize:        Settings.MaxStationSize,
                    MaxUploadsPerStation:  Settings.MaxUploadsPerStation,
                    RetentionDays:         Settings.RetentionDays,
                    MinFreeSpace:          Settings.MinFreeSpace,
                    EvictOldest:           Settings.EvictOldest);

    }


    /// <summary>
    /// Thrown when an upload cannot be kept because a storage quota or
    /// free-space floor was reached and could not (or may not) be cleared by
    /// evicting older uploads.
    /// </summary>
    public sealed class UploadQuotaExceededException(String Message) : InvalidOperationException(Message);


    /// <summary>
    /// The uploads of a log server: each file in a directory of its charging
    /// station below the uploads directory, and one line about it in the index
    /// beside them - appended as it arrives, read back at every start.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A file is kept under a name of its own making - when it came, its
    /// number, and the name it came as, with every character a file system
    /// might mind written as '_' - so that two charging stations, or one
    /// station twice, never overwrite each other, whatever they called their
    /// file. What it was called is in the index.
    /// </para>
    /// <para>
    /// The index is JSON, one upload a line. A line that cannot be read is
    /// said and passed over, rather than refusing to start: the files it
    /// speaks of are still on the disk.
    /// </para>
    /// </remarks>
    public sealed class UploadStore
    {

        #region Data

        /// <summary>
        /// The name of the index beside the uploads.
        /// </summary>
        public const String  IndexFileName    = "uploads.jsonl";

        /// <summary>
        /// How many uploads a query brings back unless it says.
        /// </summary>
        public const Int32   DefaultPageSize  = 500;

        /// <summary>
        /// The most uploads one query may bring back.
        /// </summary>
        public const Int32   MaxPageSize      = 5_000;

        /// <summary>
        /// How long a part of a name may be on the disk.
        /// </summary>
        private const Int32  MaxPartLength    = 120;

        private readonly Lock                            storeLock  = new ();
        private readonly List<UploadEvent>               uploads    = [];
        private readonly Dictionary<UInt64, UploadEvent> byId       = [];
        private readonly TimeProvider                    timeProvider;
        private readonly Action<String>                  warn;
        private readonly Func<String, Int64?>            freeSpace;

        /// <summary>
        /// UTF-8 without a byte order mark: the index is read a line at a time,
        /// and a mark in front of the first would make it no JSON.
        /// </summary>
        private static readonly Encoding UTF8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private UploadQuota  quota;
        private UInt64       lastId;
        private Int64        totalSize;
        private Int64        evictedCount;
        private Int64        expiredCount;

        #endregion

        #region Properties

        /// <summary>
        /// The directory the uploads are kept in, given in full.
        /// </summary>
        public String       Directory     { get; }

        /// <summary>
        /// The storage limits and retention rules in effect.
        /// </summary>
        public UploadQuota  Quota
        {
            get
            {
                lock (storeLock)
                    return quota;
            }
            set
            {
                lock (storeLock)
                    quota = value ?? new UploadQuota();
            }
        }

        /// <summary>
        /// The index file.
        /// </summary>
        public String       IndexFile
            => Path.Combine(Directory, IndexFileName);

        /// <summary>
        /// How many uploads are kept.
        /// </summary>
        public Int32        Count
        {
            get
            {
                lock (storeLock)
                    return uploads.Count;
            }
        }

        /// <summary>
        /// How many bytes they are together.
        /// </summary>
        public Int64        TotalSize
        {
            get
            {
                lock (storeLock)
                    return totalSize;
            }
        }

        /// <summary>
        /// How many older uploads were evicted to make room for newer ones
        /// since this store was opened.
        /// </summary>
        public Int64        EvictedCount
            => Interlocked.Read(ref evictedCount);

        /// <summary>
        /// How many uploads expired past <see cref="UploadQuota.RetentionDays"/>
        /// and were removed since this store was opened.
        /// </summary>
        public Int64        ExpiredCount
            => Interlocked.Read(ref expiredCount);

        /// <summary>
        /// The free bytes currently reported on the volume of the uploads, or
        /// null where the operating system does not say.
        /// </summary>
        public Int64?       AvailableFreeSpace
            => freeSpace(Directory);

        /// <summary>
        /// The newest upload, or null.
        /// </summary>
        public UploadEvent? Latest
        {
            get
            {
                lock (storeLock)
                    return uploads.Count > 0 ? uploads[^1] : null;
            }
        }

        /// <summary>
        /// Every upload, the oldest first.
        /// </summary>
        public IReadOnlyList<UploadEvent> All
        {
            get
            {
                lock (storeLock)
                    return [.. uploads];
            }
        }

        #endregion

        #region Events

        /// <summary>
        /// Raised after an upload was kept.
        /// </summary>
        public event Action<UploadEvent>? OnUploaded;

        /// <summary>
        /// Raised after an upload was removed (by hand, by eviction, or by
        /// expiration).
        /// </summary>
        public event Action<UploadEvent>? OnRemoved;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The uploads kept in the given directory.
        /// </summary>
        /// <param name="Directory">The directory, given in full; made where it is not there.</param>
        /// <param name="TimeProvider">What the time is.</param>
        /// <param name="Warn">Where what is wrong with the index is said.</param>
        /// <param name="Quota">The storage quotas and retention rules, or null for none.</param>
        /// <param name="FreeSpace">How many free bytes remain on the volume of the given directory; the system's <see cref="DriveInfo"/> by default.</param>
        public UploadStore(String                 Directory,
                           TimeProvider?          TimeProvider  = null,
                           Action<String>?        Warn          = null,
                           UploadQuota?           Quota         = null,
                           Func<String, Int64?>?  FreeSpace     = null)
        {

            if (String.IsNullOrWhiteSpace(Directory) || !Path.IsPathFullyQualified(Directory))
                throw new ArgumentException($"The uploads need a directory given in full, not '{Directory}'.", nameof(Directory));

            this.Directory     = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Directory));
            this.timeProvider  = TimeProvider ?? System.TimeProvider.System;
            this.warn          = Warn         ?? (_ => { });
            this.quota         = Quota        ?? new UploadQuota();
            this.freeSpace     = FreeSpace    ?? DefaultFreeSpace;

        }

        #endregion


        #region Load()

        /// <summary>
        /// Read the index; how many uploads it holds (after expiring any past
        /// <see cref="UploadQuota.RetentionDays"/>).
        /// </summary>
        public Int32 Load()
        {

            System.IO.Directory.CreateDirectory(Directory);

            List<UploadEvent> expired = [];

            Int32 kept;

            lock (storeLock)
            {

                uploads.Clear();
                byId.Clear();
                lastId     = 0;
                totalSize  = 0;

                if (File.Exists(IndexFile))
                {

                    var lineNumber = 0;

                    foreach (var line in File.ReadLines(IndexFile, UTF8))
                    {

                        lineNumber++;

                        if (String.IsNullOrWhiteSpace(line))
                            continue;

                        try
                        {

                            if (ParseLine(line.TrimStart((Char) 0xFEFF)) is JObject json &&
                                UploadEvent.TryParse(json, out var upload))
                            {
                                if (byId.TryAdd(upload.Id, upload))
                                {
                                    uploads.Add(upload);
                                    totalSize += upload.Size;
                                }
                                lastId = Math.Max(lastId, upload.Id);
                                continue;
                            }

                        }
                        catch (JsonException)
                        { }

                        warn($"Line {lineNumber} of '{IndexFile}' is no upload, and was passed over.");

                    }

                    uploads.Sort((a, b) => a.Timestamp != b.Timestamp
                                               ? a.Timestamp.CompareTo(b.Timestamp)
                                               : a.Id.CompareTo(b.Id));

                    expired = CollectExpiredLocked(timeProvider.GetUtcNow());

                    if (expired.Count > 0)
                        ApplyRemovalsLocked(expired, IsEviction: false, IsExpiration: true);

                }

                kept = uploads.Count;

            }

            foreach (var one in expired)
                Raise(OnRemoved, one);

            return kept;

        }

        #endregion

        #region ExpireNow()

        /// <summary>
        /// Remove every upload older than <see cref="UploadQuota.RetentionDays"/>;
        /// returns the uploads that were expired and removed.
        /// </summary>
        public IReadOnlyList<UploadEvent> ExpireNow()
        {

            if (Quota.RetentionDays is null)
                return [];

            List<UploadEvent> expired;

            lock (storeLock)
            {

                expired = CollectExpiredLocked(timeProvider.GetUtcNow());

                if (expired.Count == 0)
                    return [];

                ApplyRemovalsLocked(expired, IsEviction: false, IsExpiration: true);

            }

            foreach (var one in expired)
                Raise(OnRemoved, one);

            return expired;

        }

        #endregion

        #region CanAccept(ChargingStation, IncomingSize, FileAlreadyOnVolume, out Refusal)

        /// <summary>
        /// Whether an upload of the given size for the given charging station
        /// can fit within the configured <see cref="Quota"/> right now (taking
        /// any pending expiration and allowed evictions into account), without
        /// changing the store.
        /// </summary>
        public Boolean CanAccept(String                            ChargingStation,
                                 Int64                             IncomingSize,
                                 Boolean                           FileAlreadyOnVolume,
                                 [NotNullWhen(false)] out String?  Refusal)
        {

            System.IO.Directory.CreateDirectory(Directory);

            lock (storeLock)
            {

                var now      = timeProvider.GetUtcNow();
                var expired  = CollectExpiredLocked(now);

                return TryPlanQuotaLocked(ChargingStation,
                                          IncomingSize,
                                          FileAlreadyOnVolume,
                                          expired,
                                          out _,
                                          out Refusal);

            }

        }

        #endregion


        #region KeepBytes(...)

        /// <summary>
        /// Keep what an upload brought as bytes in memory.
        /// </summary>
        public UploadEvent KeepBytes(Byte[]          Content,
                                     UploadProtocol  Protocol,
                                     String          Uploader,
                                     String          ChargingStation,
                                     String          FileName,
                                     String          RemoteAddress,
                                     String?         ContentType  = null,
                                     String?         UserAgent    = null)

            => Keep(target => File.WriteAllBytes(target, Content),
                    Content.LongLength,
                    Convert.ToHexStringLower(SHA256.HashData(Content)),
                    FileAlreadyOnVolume: false,
                    Protocol, Uploader, ChargingStation, FileName, RemoteAddress, ContentType, UserAgent);

        #endregion

        #region KeepFile(...)

        /// <summary>
        /// Keep a file that is on the disk already - one SFTP put in place, one
        /// an HTTP upload was written to as it arrived - by moving it into the
        /// store. It has to lie on the same volume as the store, so that the
        /// move is a rename and not a copy.
        /// </summary>
        /// <param name="KnownSize">Its size in bytes, where already counted as it arrived.</param>
        /// <param name="KnownSHA256">Its lower-case hex SHA-256, where already hashed as it arrived.</param>
        public UploadEvent KeepFile(String          File,
                                    UploadProtocol  Protocol,
                                    String          Uploader,
                                    String          ChargingStation,
                                    String          FileName,
                                    String          RemoteAddress,
                                    String?         ContentType  = null,
                                    String?         UserAgent    = null,
                                    Int64?          KnownSize    = null,
                                    String?         KnownSHA256  = null)
        {

            Int64   size;
            String  sha256;

            if (KnownSize is Int64 s && !String.IsNullOrEmpty(KnownSHA256))
            {
                size    = s;
                sha256  = KnownSHA256;
            }
            else
            {
                using var stream = System.IO.File.OpenRead(File);
                size    = stream.Length;
                sha256  = Convert.ToHexStringLower(SHA256.HashData(stream));
            }

            return Keep(target => System.IO.File.Move(File, target),
                        size,
                        sha256,
                        FileAlreadyOnVolume: true,
                        Protocol, Uploader, ChargingStation, FileName, RemoteAddress, ContentType, UserAgent);

        }

        #endregion

        #region (private) Keep(...)

        private UploadEvent Keep(Action<String>  Write,
                                 Int64           Size,
                                 String          SHA256,
                                 Boolean         FileAlreadyOnVolume,
                                 UploadProtocol  Protocol,
                                 String          Uploader,
                                 String          ChargingStation,
                                 String          FileName,
                                 String          RemoteAddress,
                                 String?         ContentType,
                                 String?         UserAgent)
        {

            System.IO.Directory.CreateDirectory(Directory);

            List<UploadEvent>  expired  = [];
            List<UploadEvent>  evicted  = [];
            String?            refusal  = null;
            UploadEvent?       upload   = null;

            lock (storeLock)
            {

                var now  = timeProvider.GetUtcNow();
                expired  = CollectExpiredLocked(now);

                if (!TryPlanQuotaLocked(ChargingStation,
                                        Size,
                                        FileAlreadyOnVolume,
                                        expired,
                                        out evicted,
                                        out refusal))
                {

                    if (expired.Count > 0)
                        ApplyRemovalsLocked(expired, IsEviction: false, IsExpiration: true);

                }
                else
                {

                    if (expired.Count > 0)
                        ApplyRemovalsLocked(expired, IsEviction: false, IsExpiration: true);

                    if (evicted.Count > 0)
                        ApplyRemovalsLocked(evicted, IsEviction: true, IsExpiration: false);

                    var id                = ++lastId;
                    var stationDirectory  = SafePart(ChargingStation);
                    var name              = $"{now.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture)}-{id}-{SafePart(FileName)}";
                    var storedAs          = $"{stationDirectory}/{name}";
                    var target            = Path.Combine(Directory, stationDirectory, name);

                    System.IO.Directory.CreateDirectory(Path.Combine(Directory, stationDirectory));

                    Write(target);

                    upload = new UploadEvent(id,
                                             now,
                                             Protocol,
                                             Uploader,
                                             ChargingStation,
                                             FileName,
                                             storedAs,
                                             Size,
                                             SHA256,
                                             RemoteAddress,
                                             ContentType,
                                             UserAgent);

                    File.AppendAllText(IndexFile, upload.ToJSON().ToString(Formatting.None) + "\n", UTF8);

                    // In the order of their time, which a file that took long to
                    // arrive and one that did not may not have had.
                    var at = uploads.FindLastIndex(other => other.Timestamp <= upload.Timestamp) + 1;
                    uploads.Insert(at, upload);
                    byId[upload.Id]  = upload;
                    totalSize       += upload.Size;

                }

            }

            foreach (var one in expired)
                Raise(OnRemoved, one);

            if (refusal is not null)
                throw new UploadQuotaExceededException(refusal);

            foreach (var one in evicted)
                Raise(OnRemoved, one);

            Raise(OnUploaded, upload!);

            return upload!;

        }

        #endregion

        #region (private) TryKeepWrapper / Quota & Retention Helpers

        private List<UploadEvent> CollectExpiredLocked(DateTimeOffset Now)
        {

            if (Quota.RetentionDays is not Int32 days)
                return [];

            var cutoff = Now - TimeSpan.FromDays(days);

            return uploads.Where(upload => upload.Timestamp < cutoff).ToList();

        }

        private Boolean TryPlanQuotaLocked(String                            ChargingStation,
                                           Int64                             IncomingSize,
                                           Boolean                           FileAlreadyOnVolume,
                                           List<UploadEvent>                 Expired,
                                           out List<UploadEvent>             ToEvict,
                                           [NotNullWhen(false)] out String?  Refusal)
        {

            ToEvict  = [];
            Refusal  = null;

            if (Quota.MaxTotalSize is Int64 maxTotal && IncomingSize > maxTotal)
            {
                Refusal = $"The file ({LogServerNode.SizeOf(IncomingSize)}) is larger than the {LogServerNode.SizeOf(maxTotal)} this log server keeps in all (\"maxTotalSize\").";
                return false;
            }

            if (Quota.MaxStationSize is Int64 maxStation && IncomingSize > maxStation)
            {
                Refusal = $"The file ({LogServerNode.SizeOf(IncomingSize)}) is larger than the {LogServerNode.SizeOf(maxStation)} kept for one charging station (\"maxStationSize\").";
                return false;
            }

            var gone          = Expired.Select(one => one.Id).ToHashSet();
            var freedBytes    = Expired.Sum(one => one.Size);
            var remaining     = uploads.Where(one => !gone.Contains(one.Id)).ToList();

            // 1. Per-station count and byte limits.
            var stationItems  = remaining.Where(one => String.Equals(one.ChargingStation, ChargingStation, StringComparison.OrdinalIgnoreCase)).ToList();
            var stationCount  = stationItems.Count;
            var stationBytes  = stationItems.Sum(one => one.Size);
            var stationIndex  = 0;

            while ((Quota.MaxUploadsPerStation is Int32 maxStCount && stationCount + 1 > maxStCount) ||
                   (Quota.MaxStationSize       is Int64 maxStBytes && stationBytes + IncomingSize > maxStBytes))
            {

                if (!Quota.EvictOldest || stationIndex >= stationItems.Count)
                {
                    Refusal = Quota.MaxUploadsPerStation is Int32 stCount && stationCount + 1 > stCount
                                  ? $"'{ChargingStation}' already has {stationCount} upload(s), the limit of \"maxUploadsPerStation\" ({stCount})."
                                  : $"'{ChargingStation}' would exceed its {LogServerNode.SizeOf(Quota.MaxStationSize!.Value)} storage limit (\"maxStationSize\").";
                    return false;
                }

                var victim = stationItems[stationIndex++];
                ToEvict.Add(victim);
                gone.Add(victim.Id);
                freedBytes   += victim.Size;
                stationCount -= 1;
                stationBytes -= victim.Size;

            }

            // 2. Global count and byte limits.
            var allRemaining  = remaining.Where(one => !gone.Contains(one.Id)).ToList();
            var allCount      = allRemaining.Count;
            var allBytes      = allRemaining.Sum(one => one.Size);
            var allIndex      = 0;

            while ((Quota.MaxUploads   is Int32 maxCount && allCount + 1 > maxCount) ||
                   (Quota.MaxTotalSize is Int64 maxBytes && allBytes + IncomingSize > maxBytes))
            {

                if (!Quota.EvictOldest || allIndex >= allRemaining.Count)
                {
                    Refusal = Quota.MaxUploads is Int32 count && allCount + 1 > count
                                  ? $"The log server already keeps {allCount} upload(s), the limit of \"maxUploads\" ({count})."
                                  : $"The upload would exceed the {LogServerNode.SizeOf(Quota.MaxTotalSize!.Value)} this log server keeps in all (\"maxTotalSize\").";
                    return false;
                }

                var victim = allRemaining[allIndex++];
                ToEvict.Add(victim);
                gone.Add(victim.Id);
                freedBytes += victim.Size;
                allCount   -= 1;
                allBytes   -= victim.Size;

            }

            // 3. Minimum free disk space on the volume.
            if (Quota.MinFreeSpace is Int64 minFree &&
                freeSpace(Directory) is Int64 availableNow)
            {

                var availableAfter = availableNow + freedBytes - (FileAlreadyOnVolume ? 0L : IncomingSize);

                while (availableAfter < minFree)
                {

                    if (!Quota.EvictOldest || allIndex >= allRemaining.Count)
                    {
                        Refusal = $"Too little free space remains on the volume of the uploads: at least {LogServerNode.SizeOf(minFree)} must stay free (\"minFreeSpace\").";
                        return false;
                    }

                    var victim = allRemaining[allIndex++];
                    ToEvict.Add(victim);
                    gone.Add(victim.Id);
                    freedBytes     += victim.Size;
                    availableAfter += victim.Size;

                }

            }

            return true;

        }

        private void ApplyRemovalsLocked(List<UploadEvent>  Removals,
                                         Boolean            IsEviction,
                                         Boolean            IsExpiration)
        {

            if (Removals.Count == 0)
                return;

            var ids        = Removals.Select(one => one.Id).ToHashSet();
            var remaining  = uploads.Where(one => !ids.Contains(one.Id)).ToList();

            WriteIndexLocked(remaining);

            foreach (var removed in Removals)
            {

                uploads.Remove(removed);
                byId.Remove(removed.Id);
                totalSize = Math.Max(0L, totalSize - removed.Size);

                DeleteUploadFile(removed);

                if (IsEviction)
                    Interlocked.Increment(ref evictedCount);

                if (IsExpiration)
                    Interlocked.Increment(ref expiredCount);

            }

        }

        private void WriteIndexLocked(IEnumerable<UploadEvent> Remaining)
        {

            var temporary = IndexFile + ".new";

            using (var writer = new StreamWriter(temporary, append: false, UTF8))
            {
                foreach (var upload in Remaining)
                    writer.WriteLine(upload.ToJSON().ToString(Formatting.None));
            }

            File.Move(temporary, IndexFile, overwrite: true);

        }

        private void DeleteUploadFile(UploadEvent Removed)
        {

            try
            {

                var file = FileOf(Removed);

                if (File.Exists(file))
                    File.Delete(file);

                // The directory of a charging station goes with its last file.
                if (Path.GetDirectoryName(file) is String directory &&
                    !String.Equals(directory, Directory, StringComparison.OrdinalIgnoreCase) &&
                    System.IO.Directory.Exists(directory) &&
                    !System.IO.Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    System.IO.Directory.Delete(directory);
                }

            }
            catch (Exception problem)
            {
                warn($"The file of upload {Removed.Id} could not be removed: {problem.Message}");
            }

        }

        private static Int64? DefaultFreeSpace(String DirectoryPath)
        {
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(DirectoryPath));
                if (String.IsNullOrEmpty(root))
                    return null;
                var drive = new DriveInfo(root);
                return drive.IsReady ? drive.AvailableFreeSpace : null;
            }
            catch
            {
                return null;
            }
        }

        #endregion

        #region TryGet(Id, out Upload)

        /// <summary>
        /// The upload of the given number.
        /// </summary>
        public Boolean TryGet(UInt64 Id, out UploadEvent? Upload)
        {
            lock (storeLock)
                return byId.TryGetValue(Id, out Upload);
        }

        #endregion

        #region FileOf(Upload)

        /// <summary>
        /// Where the file of the given upload lies - in the uploads directory
        /// and nowhere else, whatever the index says.
        /// </summary>
        /// <exception cref="InvalidOperationException">Where the index would point outside the directory.</exception>
        public String FileOf(UploadEvent Upload)
        {

            var file        = Path.GetFullPath(Path.Combine(Directory, Upload.StoredAs.Replace('/', Path.DirectorySeparatorChar)));
            var comparison  = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            if (!file.StartsWith(Directory + Path.DirectorySeparatorChar, comparison))
                throw new InvalidOperationException($"Upload {Upload.Id} would lie outside '{Directory}'.");

            return file;

        }

        #endregion

        #region Remove(Id, out Removed, out Error) / RemoveMany(...) / RemoveWhere(...)

        /// <summary>
        /// Remove an upload: its file and its line in the index.
        /// </summary>
        /// <returns>Whether there was one of that number.</returns>
        public Boolean Remove(UInt64 Id, out UploadEvent? Removed, out String? Error)
        {

            Error = null;

            lock (storeLock)
            {

                if (!byId.TryGetValue(Id, out Removed) || Removed is null)
                    return false;

                var gone       = Removed;
                var remaining  = uploads.Where(upload => upload.Id != gone.Id).ToList();

                try
                {
                    WriteIndexLocked(remaining);
                }
                catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
                {
                    Error = $"The index '{IndexFile}' could not be written: {problem.Message}";
                    return true;
                }

                uploads.Remove(Removed);
                byId.Remove(Removed.Id);
                totalSize = Math.Max(0L, totalSize - Removed.Size);

                DeleteUploadFile(Removed);

            }

            Raise(OnRemoved, Removed);

            return true;

        }

        /// <summary>
        /// Remove several uploads by number in one atomic rewrite of the index.
        /// </summary>
        public Boolean RemoveMany(IEnumerable<UInt64>             Ids,
                                  out IReadOnlyList<UploadEvent>  Removed,
                                  out String?                     Error)
        {

            var wanted = Ids.ToHashSet();

            return RemoveWhere(upload => wanted.Contains(upload.Id), out Removed, out Error);

        }

        /// <summary>
        /// Remove every upload matching <paramref name="Predicate"/> in one
        /// atomic rewrite of the index.
        /// </summary>
        public Boolean RemoveWhere(Func<UploadEvent, Boolean>      Predicate,
                                   out IReadOnlyList<UploadEvent>  Removed,
                                   out String?                     Error)
        {

            Error = null;

            List<UploadEvent> targets;

            lock (storeLock)
            {

                targets = uploads.Where(Predicate).ToList();

                if (targets.Count == 0)
                {
                    Removed = [];
                    return true;
                }

                var goneIds    = targets.Select(one => one.Id).ToHashSet();
                var remaining  = uploads.Where(upload => !goneIds.Contains(upload.Id)).ToList();

                try
                {
                    WriteIndexLocked(remaining);
                }
                catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
                {
                    Error    = $"The index '{IndexFile}' could not be written: {problem.Message}";
                    Removed  = [];
                    return false;
                }

                foreach (var one in targets)
                {
                    uploads.Remove(one);
                    byId.Remove(one.Id);
                    totalSize = Math.Max(0L, totalSize - one.Size);
                    DeleteUploadFile(one);
                }

            }

            foreach (var one in targets)
                Raise(OnRemoved, one);

            Removed = targets;
            return true;

        }

        #endregion

        #region Query(Query, out Total)

        /// <summary>
        /// The uploads a query asks for, and how many there are of them in all.
        /// </summary>
        public IReadOnlyList<UploadEvent> Query(UploadQuery  Query,
                                                out Int32    Total)
        {

            IEnumerable<UploadEvent> matching = All;

            if (Query.Uploader is { Length: > 0 } uploader)
                matching = matching.Where(upload => String.Equals(upload.Uploader, uploader, StringComparison.OrdinalIgnoreCase));

            if (Query.ChargingStation is { Length: > 0 } station)
                matching = matching.Where(upload => String.Equals(upload.ChargingStation, station, StringComparison.OrdinalIgnoreCase));

            if (Query.Search?.Trim() is { Length: > 0 } search)
            {
                var idNeedle = search.StartsWith('#') ? search[1..].Trim() : search;
                matching = matching.Where(upload =>
                               upload.FileName.       Contains(search, StringComparison.OrdinalIgnoreCase) ||
                               upload.ChargingStation.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                               upload.Uploader.       Contains(search, StringComparison.OrdinalIgnoreCase) ||
                               upload.SHA256.         Contains(search, StringComparison.OrdinalIgnoreCase) ||
                               upload.RemoteAddress.  Contains(search, StringComparison.OrdinalIgnoreCase) ||
                               upload.Protocol.ToString().Contains(search, StringComparison.OrdinalIgnoreCase) ||
                               (idNeedle.Length > 0 && upload.Id.ToString(CultureInfo.InvariantCulture) == idNeedle));
            }

            if (Query.Since is DateTimeOffset since)
                matching = matching.Where(upload => upload.Timestamp >= since);

            if (Query.Until is DateTimeOffset until)
                matching = matching.Where(upload => upload.Timestamp <  until);

            var list = matching.ToList();

            Total = list.Count;

            if (Query.Newest)
                list.Reverse();

            return [.. list.Skip(Math.Max(0, Query.Skip)).
                            Take(Math.Clamp(Query.Take, 0, MaxPageSize))];

        }

        #endregion

        #region Uploaders / ChargingStations

        /// <summary>
        /// Every account that uploaded, with how many and when last.
        /// </summary>
        public IReadOnlyList<(String Name, Int32 Uploads, DateTimeOffset Last)> Uploaders

            => [.. All.GroupBy (upload => upload.Uploader, StringComparer.OrdinalIgnoreCase).
                       Select  (group  => (group.Key, group.Count(), group.Max(upload => upload.Timestamp))).
                       OrderBy (one    => one.Key, StringComparer.OrdinalIgnoreCase)];

        /// <summary>
        /// Every charging station something was uploaded of, with how many and
        /// when last.
        /// </summary>
        public IReadOnlyList<(String Name, Int32 Uploads, DateTimeOffset Last)> ChargingStations

            => [.. All.GroupBy (upload => upload.ChargingStation, StringComparer.OrdinalIgnoreCase).
                       Select  (group  => (group.Key, group.Count(), group.Max(upload => upload.Timestamp))).
                       OrderBy (one    => one.Key, StringComparer.OrdinalIgnoreCase)];

        #endregion


        #region (static) SafePart(Text)

        /// <summary>
        /// A part of a name on the disk: letters, digits, '-', '_' and '.' as
        /// they are, every other character as '_', no dot in front, never "."
        /// or "..", and not longer than a file system likes.
        /// </summary>
        public static String SafePart(String? Text)
        {

            var safe = new String((Text ?? "").Select(c => Char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray()).
                           TrimStart('.').
                           TrimEnd  ('.');

            if (safe.Length > MaxPartLength)
                safe = safe[..MaxPartLength];

            return safe.Length == 0 ? "_" : safe;

        }

        #endregion

        #region (private static) ParseLine(Line)

        /// <summary>
        /// One line of the index as JSON - its times as the text they were
        /// written as: Newtonsoft would otherwise read them as dates, and give
        /// them back as text without their milliseconds.
        /// </summary>
        private static JObject? ParseLine(String Line)
        {

            using var reader = new JsonTextReader(new StringReader(Line)) {
                                   DateParseHandling = DateParseHandling.None
                               };

            return JToken.ReadFrom(reader) as JObject;

        }

        #endregion

        #region (private) Raise(Event, Upload)

        private void Raise(Action<UploadEvent>? Event, UploadEvent Upload)
        {
            foreach (var listener in Event?.GetInvocationList().Cast<Action<UploadEvent>>() ?? [])
            {
                try
                {
                    listener(Upload);
                }
                catch (Exception problem)
                {
                    warn($"Whoever listens to the uploads failed over upload {Upload.Id}: {problem.Message}");
                }
            }
        }

        #endregion

    }

}
