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

using System.Buffers;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;

using Newtonsoft.Json.Linq;

#endregion

namespace cloud.charging.open.LogServer
{

    /// <summary>
    /// One entry inside an uploaded archive (.zip, .tar, .tar.gz).
    /// </summary>
    public sealed record ArchiveEntryInfo(String           Path,
                                          Int64            Size,
                                          Int64?           CompressedSize  = null,
                                          DateTimeOffset?  Modified        = null)
    {

        public JObject ToJSON()
        {

            var json = new JObject(
                           new JProperty("path",  Path),
                           new JProperty("size",  Size)
                       );

            if (CompressedSize is Int64 compressed)
                json.Add(new JProperty("compressedSize", compressed));

            if (Modified is DateTimeOffset modified)
                json.Add(new JProperty("modified", modified.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)));

            return json;

        }

    }


    /// <summary>
    /// What an uploaded file turns out to be on inspection.
    /// </summary>
    public sealed record UploadInspection(String                          Kind,
                                          IReadOnlyList<ArchiveEntryInfo> Entries,
                                          Boolean                         EntriesTruncated  = false)
    {

        public JObject ToJSON(UploadEvent Upload)

            => new (
                   new JProperty("id",                Upload.Id),
                   new JProperty("fileName",          Upload.FileName),
                   new JProperty("size",              Upload.Size),
                   new JProperty("kind",              Kind),
                   new JProperty("entries",           new JArray(Entries.Select(entry => entry.ToJSON()))),
                   new JProperty("entriesTruncated",  EntriesTruncated)
               );

    }


    /// <summary>
    /// A bounded UTF-8 preview (head or tail) of an uploaded log file or of
    /// one entry inside an uploaded archive.
    /// </summary>
    public sealed record UploadPreview(String   Name,
                                       Boolean  Binary,
                                       Int64    TotalSize,
                                       Int32    ShownBytes,
                                       Boolean  Truncated,
                                       String   Mode,
                                       String?  Text)
    {

        public JObject ToJSON(UInt64 UploadId)

            => new (
                   new JProperty("id",          UploadId),
                   new JProperty("name",        Name),
                   new JProperty("binary",      Binary),
                   new JProperty("totalSize",   TotalSize),
                   new JProperty("shownBytes",  ShownBytes),
                   new JProperty("truncated",   Truncated),
                   new JProperty("mode",        Mode),
                   new JProperty("text",        Text)
               );

    }


    /// <summary>
    /// Inspects uploaded diagnostic files and archives (.zip, .tar.gz / .tgz,
    /// .tar, .gz, plain text, binary) and produces bounded head/tail previews
    /// and single-entry extractions without loading entire uploads into memory.
    /// </summary>
    public static class UploadInspector
    {

        #region Data

        public const String  KindZip               = "zip";
        public const String  KindTarGz             = "tar.gz";
        public const String  KindTar               = "tar";
        public const String  KindGzip              = "gzip";
        public const String  KindText              = "text";
        public const String  KindBinary            = "binary";

        public const Int32   DefaultPreviewBytes   = 256 * 1024;
        public const Int32   MinPreviewBytes       = 1024;
        public const Int32   MaxPreviewBytes       = 1024 * 1024;
        public const Int32   MaxListedEntries      = 2_000;

        /// <summary>
        /// Safety ceiling on decompressed bytes scanned when reading a
        /// non-seekable compressed archive or stream (zip-bomb guard).
        /// </summary>
        public const Int64   MaxDecompressedBytes  = 256L * 1024 * 1024;

        private const Int32  ProbeSize             = 8 * 1024;

        #endregion


        #region Inspect(FilePath, FileName)

        /// <summary>
        /// Inspect the uploaded file on disk: classify its format and, where
        /// it is an archive, list its entries.
        /// </summary>
        public static UploadInspection Inspect(String  FilePath,
                                               String  FileName)
        {

            using var raw = OpenSharedRead(FilePath);

            if (raw.Length == 0)
                return new UploadInspection(KindText, []);

            Span<Byte> header = stackalloc Byte[512];
            var headerLen     = ReadFully(raw, header);
            var firstBytes    = header[..headerLen];

            // 1. ZIP archive ("PK\x03\x04" or empty "PK\x05\x06").
            if (IsZipSignature(firstBytes))
            {
                try
                {
                    raw.Position = 0;
                    using var zip = new ZipArchive(raw, ZipArchiveMode.Read, leaveOpen: true);

                    var entries    = new List<ArchiveEntryInfo>();
                    var truncated  = false;

                    foreach (var entry in zip.Entries)
                    {

                        var normalized = NormalizeArchivePath(entry.FullName);

                        if (String.IsNullOrEmpty(normalized) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                            continue;

                        if (entries.Count >= MaxListedEntries)
                        {
                            truncated = true;
                            break;
                        }

                        entries.Add(new ArchiveEntryInfo(normalized,
                                                         entry.Length,
                                                         entry.CompressedLength,
                                                         entry.LastWriteTime.Year > 1980 ? entry.LastWriteTime : null));

                    }

                    return new UploadInspection(KindZip, entries, truncated);
                }
                catch
                {
                    // Fall through if a file begins with PK but is no valid zip.
                }
            }

            // 2. GZIP stream (0x1F 0x8B): either a .tar.gz / .tgz or a single .gz file.
            if (IsGzipSignature(firstBytes))
            {
                try
                {
                    raw.Position = 0;
                    if (LooksLikeTarInsideGzip(raw, FileName))
                    {
                        raw.Position = 0;
                        using var limited = new BoundedReadStream(new GZipStream(raw, CompressionMode.Decompress, leaveOpen: true), MaxDecompressedBytes);
                        var (entries, truncated) = ListTarEntries(limited);
                        return new UploadInspection(KindTarGz, entries, truncated);
                    }

                    return new UploadInspection(KindGzip, []);
                }
                catch
                {
                    return new UploadInspection(KindBinary, []);
                }
            }

            // 3. Uncompressed TAR archive ("ustar" magic at offset 257, or .tar extension that reads cleanly).
            if (IsTarSignature(firstBytes) || FileName.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    raw.Position = 0;
                    var (entries, truncated) = ListTarEntries(raw);
                    if (entries.Count > 0 || IsTarSignature(firstBytes))
                        return new UploadInspection(KindTar, entries, truncated);
                }
                catch
                { }
            }

            // 4. Plain text vs binary.
            raw.Position = 0;
            var probeBuffer = new Byte[Math.Min(ProbeSize, (Int32) Math.Min(raw.Length, ProbeSize))];
            var probeLen    = ReadFully(raw, probeBuffer);

            return LooksBinary(probeBuffer.AsSpan(0, probeLen))
                       ? new UploadInspection(KindBinary, [])
                       : new UploadInspection(KindText, []);

        }

        #endregion

        #region Preview(FilePath, FileName, EntryPath, Tail, MaxBytes)

        /// <summary>
        /// Produce a bounded UTF-8 head or tail preview of the file or of one
        /// entry inside an archive.
        /// </summary>
        public static UploadPreview Preview(String   FilePath,
                                            String   FileName,
                                            String?  EntryPath  = null,
                                            Boolean  Tail       = false,
                                            Int32    MaxBytes   = DefaultPreviewBytes)
        {

            MaxBytes = Math.Clamp(MaxBytes, MinPreviewBytes, MaxPreviewBytes);

            var mode        = Tail ? "tail" : "head";
            var inspection  = Inspect(FilePath, FileName);

            if (inspection.Kind is KindZip or KindTar or KindTarGz)
            {

                if (String.IsNullOrWhiteSpace(EntryPath))
                    throw new ArgumentException($"'{FileName}' is a {inspection.Kind} archive: name the entry to preview with 'entry'.");

                var wanted = NormalizeArchivePath(EntryPath);

                using var raw = OpenSharedRead(FilePath);

                if (inspection.Kind == KindZip)
                {
                    using var zip   = new ZipArchive(raw, ZipArchiveMode.Read, leaveOpen: false);
                    var found       = zip.Entries.FirstOrDefault(e => !e.FullName.EndsWith('/') &&
                                                                      !e.FullName.EndsWith('\\') &&
                                                                      String.Equals(NormalizeArchivePath(e.FullName), wanted, StringComparison.Ordinal));
                    if (found is null)
                        throw new FileNotFoundException($"There is no '{wanted}' in '{FileName}'.");

                    using var entryStream = new BoundedReadStream(found.Open(), MaxDecompressedBytes);
                    return PreviewStream(entryStream, wanted, Tail, MaxBytes, mode, KnownLength: null);
                }

                Stream tarSource = inspection.Kind == KindTarGz
                                       ? new BoundedReadStream(new GZipStream(raw, CompressionMode.Decompress, leaveOpen: false), MaxDecompressedBytes)
                                       : raw;

                using (tarSource)
                {
                    using var tar = new TarReader(tarSource, leaveOpen: true);
                    TarEntry? entry;

                    while ((entry = tar.GetNextEntry(copyData: false)) is not null)
                    {
                        if (entry.EntryType is TarEntryType.Directory)
                            continue;

                        if (String.Equals(NormalizeArchivePath(entry.Name), wanted, StringComparison.Ordinal))
                        {
                            if (entry.DataStream is null)
                                return new UploadPreview(wanted, Binary: false, TotalSize: 0, ShownBytes: 0, Truncated: false, Mode: mode, Text: "");

                            using var bounded = new BoundedReadStream(entry.DataStream, MaxDecompressedBytes);
                            return PreviewStream(bounded, wanted, Tail, MaxBytes, mode, KnownLength: entry.Length >= 0 ? entry.Length : null);
                        }
                    }
                }

                throw new FileNotFoundException($"There is no '{wanted}' in '{FileName}'.");

            }

            if (!String.IsNullOrWhiteSpace(EntryPath))
                throw new ArgumentException($"'{FileName}' is no archive.");

            if (inspection.Kind == KindGzip)
            {
                using var raw   = OpenSharedRead(FilePath);
                using var gzip  = new BoundedReadStream(new GZipStream(raw, CompressionMode.Decompress, leaveOpen: false), MaxDecompressedBytes);
                var display     = FileName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) && FileName.Length > 3
                                      ? FileName[..^3]
                                      : FileName;
                return PreviewStream(gzip, display, Tail, MaxBytes, mode, KnownLength: null);
            }

            if (inspection.Kind == KindBinary)
            {
                var length = new FileInfo(FilePath).Length;
                return new UploadPreview(FileName, Binary: true, TotalSize: length, ShownBytes: 0, Truncated: false, Mode: mode, Text: null);
            }

            using (var file = OpenSharedRead(FilePath))
                return PreviewSeekableFile(file, FileName, Tail, MaxBytes, mode);

        }

        #endregion

        #region OpenArchiveEntryToTempStream(FilePath, FileName, EntryPath, out EntryFileName, out Length)

        /// <summary>
        /// Extract a single entry out of an archive (.zip, .tar, .tar.gz) into
        /// a self-deleting temporary stream whose exact length is known.
        /// </summary>
        public static Stream OpenArchiveEntry(String      FilePath,
                                              String      FileName,
                                              String      EntryPath,
                                              out String  EntryFileName,
                                              out Int64   Length)
        {

            var wanted      = NormalizeArchivePath(EntryPath);
            var inspection  = Inspect(FilePath, FileName);

            if (inspection.Kind is not (KindZip or KindTar or KindTarGz))
                throw new ArgumentException($"'{FileName}' is no archive.");

            EntryFileName = Path.GetFileName(wanted.Replace('/', Path.DirectorySeparatorChar));
            if (String.IsNullOrWhiteSpace(EntryFileName))
                EntryFileName = "entry.bin";

            using var raw = OpenSharedRead(FilePath);

            if (inspection.Kind == KindZip)
            {
                using var zip = new ZipArchive(raw, ZipArchiveMode.Read, leaveOpen: false);
                var found     = zip.Entries.FirstOrDefault(e => !e.FullName.EndsWith('/') &&
                                                                !e.FullName.EndsWith('\\') &&
                                                                String.Equals(NormalizeArchivePath(e.FullName), wanted, StringComparison.Ordinal))
                                ?? throw new FileNotFoundException($"There is no '{wanted}' in '{FileName}'.");

                using var source = new BoundedReadStream(found.Open(), MaxDecompressedBytes);
                return CopyToTempStream(source, out Length);
            }

            Stream tarSource = inspection.Kind == KindTarGz
                                   ? new BoundedReadStream(new GZipStream(raw, CompressionMode.Decompress, leaveOpen: false), MaxDecompressedBytes)
                                   : raw;

            using (tarSource)
            {
                using var tar = new TarReader(tarSource, leaveOpen: true);
                TarEntry? entry;

                while ((entry = tar.GetNextEntry(copyData: false)) is not null)
                {
                    if (entry.EntryType is TarEntryType.Directory)
                        continue;

                    if (String.Equals(NormalizeArchivePath(entry.Name), wanted, StringComparison.Ordinal))
                    {
                        if (entry.DataStream is null)
                        {
                            Length = 0;
                            return Stream.Null;
                        }

                        using var source = new BoundedReadStream(entry.DataStream, MaxDecompressedBytes);
                        return CopyToTempStream(source, out Length);
                    }
                }
            }

            throw new FileNotFoundException($"There is no '{wanted}' in '{FileName}'.");

        }

        private static Stream CopyToTempStream(Stream     Source,
                                               out Int64  Length)
        {

            var tempPath = Path.Combine(Path.GetTempPath(), $"logserver-entry-{Guid.NewGuid():N}.tmp");
            var temp     = new FileStream(tempPath,
                                          FileMode.CreateNew,
                                          FileAccess.ReadWrite,
                                          FileShare.None,
                                          80 * 1024,
                                          FileOptions.Asynchronous | FileOptions.DeleteOnClose);

            try
            {
                Source.CopyTo(temp, 80 * 1024);
                Length         = temp.Length;
                temp.Position  = 0;
                return temp;
            }
            catch
            {
                temp.Dispose();
                throw;
            }

        }

        #endregion


        #region (private) PreviewSeekableFile / PreviewStream

        private static UploadPreview PreviewSeekableFile(FileStream  File,
                                                         String      Name,
                                                         Boolean     Tail,
                                                         Int32       MaxBytes,
                                                         String      Mode)
        {

            var totalLength = File.Length;

            if (totalLength == 0)
                return new UploadPreview(Name, Binary: false, TotalSize: 0, ShownBytes: 0, Truncated: false, Mode: Mode, Text: "");

            if (!Tail || totalLength <= MaxBytes)
            {

                var toRead     = (Int32) Math.Min(totalLength, MaxBytes);
                var buffer     = new Byte[toRead];
                var read       = ReadFully(File, buffer);
                var truncated  = totalLength > read;

                if (LooksBinary(buffer.AsSpan(0, Math.Min(read, ProbeSize))))
                    return new UploadPreview(Name, Binary: true, TotalSize: totalLength, ShownBytes: 0, Truncated: false, Mode: Mode, Text: null);

                var text = DecodeHead(buffer.AsSpan(0, read), truncated, out var shown);
                return new UploadPreview(Name, Binary: false, TotalSize: totalLength, ShownBytes: shown, Truncated: truncated, Mode: Mode, Text: text);

            }

            // Seekable tail: check the first bytes for binary, then jump straight to the end.
            Span<Byte> probe = stackalloc Byte[(Int32) Math.Min(ProbeSize, totalLength)];
            var probeRead    = ReadFully(File, probe);

            if (LooksBinary(probe[..probeRead]))
                return new UploadPreview(Name, Binary: true, TotalSize: totalLength, ShownBytes: 0, Truncated: false, Mode: Mode, Text: null);

            File.Position   = totalLength - MaxBytes;
            var tailBuffer  = new Byte[MaxBytes];
            var tailRead    = ReadFully(File, tailBuffer);
            var tailText    = DecodeTail(tailBuffer.AsSpan(0, tailRead), Truncated: true, out var tailShown);

            return new UploadPreview(Name, Binary: false, TotalSize: totalLength, ShownBytes: tailShown, Truncated: true, Mode: Mode, Text: tailText);

        }

        private static UploadPreview PreviewStream(Stream   Source,
                                                   String   Name,
                                                   Boolean  Tail,
                                                   Int32    MaxBytes,
                                                   String   Mode,
                                                   Int64?   KnownLength)
        {

            var probe      = new Byte[ProbeSize];
            var probeRead  = ReadFully(Source, probe);

            if (probeRead == 0)
                return new UploadPreview(Name, Binary: false, TotalSize: 0, ShownBytes: 0, Truncated: false, Mode: Mode, Text: "");

            if (LooksBinary(probe.AsSpan(0, probeRead)))
            {
                var total = KnownLength ?? probeRead + DrainLength(Source);
                return new UploadPreview(Name, Binary: true, TotalSize: total, ShownBytes: 0, Truncated: false, Mode: Mode, Text: null);
            }

            if (!Tail)
            {

                var head       = new Byte[MaxBytes];
                var copied     = Math.Min(probeRead, MaxBytes);
                Buffer.BlockCopy(probe, 0, head, 0, copied);

                var remaining  = MaxBytes - copied;
                var more       = remaining > 0 ? ReadFully(Source, head.AsSpan(copied, remaining)) : 0;
                var headLen    = copied + more;

                // See whether more follows (and measure total length if unknown).
                Span<Byte> one = stackalloc Byte[1];
                var extra      = probeRead > MaxBytes ? (probeRead - MaxBytes) : 0;
                var next       = extra > 0 ? 1 : Source.Read(one);
                var truncated  = next > 0;
                var total      = KnownLength ?? (headLen + extra + (extra == 0 ? next : 0) + (truncated ? DrainLength(Source) : 0));

                var text       = DecodeHead(head.AsSpan(0, headLen), truncated, out var shown);
                return new UploadPreview(Name, Binary: false, TotalSize: total, ShownBytes: shown, Truncated: truncated, Mode: Mode, Text: text);

            }

            // Rolling tail buffer of MaxBytes over a non-seekable stream.
            var window     = new Byte[MaxBytes];
            var totalRead  = 0L;
            var chunk      = ArrayPool<Byte>.Shared.Rent(64 * 1024);

            try
            {

                AppendToWindow(window, ref totalRead, probe.AsSpan(0, probeRead));

                Int32 n;
                while ((n = Source.Read(chunk, 0, chunk.Length)) > 0)
                    AppendToWindow(window, ref totalRead, chunk.AsSpan(0, n));

            }
            finally
            {
                ArrayPool<Byte>.Shared.Return(chunk);
            }

            var isTruncated  = totalRead > MaxBytes;
            var validLen     = (Int32) Math.Min(totalRead, MaxBytes);
            var slice        = isTruncated ? window.AsSpan(0, MaxBytes) : window.AsSpan(0, validLen);
            var decoded      = isTruncated
                                   ? DecodeTail(slice, Truncated: true, out var shownBytes)
                                   : DecodeHead(slice, Truncated: false, out shownBytes);

            return new UploadPreview(Name, Binary: false, TotalSize: totalRead, ShownBytes: shownBytes, Truncated: isTruncated, Mode: Mode, Text: decoded);

        }

        private static void AppendToWindow(Byte[]             Window,
                                           ref Int64          TotalRead,
                                           ReadOnlySpan<Byte> Incoming)
        {

            var cap = Window.Length;

            if (Incoming.Length >= cap)
            {
                Incoming[^cap..].CopyTo(Window);
                TotalRead += Incoming.Length;
                return;
            }

            var filled = (Int32) Math.Min(TotalRead, cap);

            if (filled + Incoming.Length <= cap)
            {
                Incoming.CopyTo(Window.AsSpan(filled));
            }
            else
            {
                var keep = cap - Incoming.Length;
                Window.AsSpan(filled - keep, keep).CopyTo(Window);
                Incoming.CopyTo(Window.AsSpan(keep));
            }

            TotalRead += Incoming.Length;

        }

        private static Int64 DrainLength(Stream Source)
        {
            var total  = 0L;
            var buffer = ArrayPool<Byte>.Shared.Rent(64 * 1024);
            try
            {
                Int32 n;
                while ((n = Source.Read(buffer, 0, buffer.Length)) > 0)
                    total += n;
            }
            catch (InvalidDataException)
            {
                // BoundedReadStream cap reached while measuring.
            }
            finally
            {
                ArrayPool<Byte>.Shared.Return(buffer);
            }
            return total;
        }

        #endregion

        #region (private) UTF-8 Boundary Decoding & Format Helpers

        private static String DecodeHead(ReadOnlySpan<Byte>  Bytes,
                                         Boolean             Truncated,
                                         out Int32           ShownBytes)
        {

            // Strip UTF-8 BOM if present.
            if (Bytes.Length >= 3 && Bytes[0] == 0xEF && Bytes[1] == 0xBB && Bytes[2] == 0xBF)
                Bytes = Bytes[3..];

            if (Truncated && Bytes.Length > 0)
            {
                // Trim an incomplete trailing multi-byte UTF-8 sequence.
                var back = 0;
                while (back < 3 && back < Bytes.Length && (Bytes[^(back + 1)] & 0xC0) == 0x80)
                    back++;

                if (back < Bytes.Length)
                {
                    var lead = Bytes[^(back + 1)];
                    var expected = lead >= 0xF0 ? 4
                                 : lead >= 0xE0 ? 3
                                 : lead >= 0xC0 ? 2
                                 : 1;
                    if (expected > back + 1)
                        Bytes = Bytes[..^(back + 1)];
                }
            }

            ShownBytes = Bytes.Length;
            return Encoding.UTF8.GetString(Bytes);

        }

        private static String DecodeTail(ReadOnlySpan<Byte>  Bytes,
                                         Boolean             Truncated,
                                         out Int32           ShownBytes)
        {

            var start = 0;

            if (Truncated)
            {
                // Skip leading UTF-8 continuation bytes.
                while (start < Bytes.Length && start < 4 && (Bytes[start] & 0xC0) == 0x80)
                    start++;

                // Start cleanly at the next line break if one is near the top.
                var newline = Bytes[start..Math.Min(Bytes.Length, start + 512)].IndexOf((Byte) '\n');
                if (newline >= 0 && start + newline + 1 < Bytes.Length)
                    start += newline + 1;
            }

            var slice  = Bytes[start..];
            ShownBytes = slice.Length;
            return Encoding.UTF8.GetString(slice);

        }

        private static Boolean LooksBinary(ReadOnlySpan<Byte> Sample)
        {

            if (Sample.Length == 0)
                return false;

            var suspicious = 0;

            for (var i = 0; i < Sample.Length; i++)
            {
                var b = Sample[i];

                if (b == 0)
                    return true;

                if (b < 0x20 && b is not (Byte) '\t' and not (Byte) '\n' and not (Byte) '\r' and not 0x0C and not 0x1B)
                    suspicious++;
            }

            return suspicious * 20 > Sample.Length;

        }

        private static Boolean IsZipSignature(ReadOnlySpan<Byte> Header)
            => Header.Length >= 4 &&
               Header[0] == 0x50 &&
               Header[1] == 0x4B &&
               ((Header[2] == 0x03 && Header[3] == 0x04) ||
                (Header[2] == 0x05 && Header[3] == 0x06));

        private static Boolean IsGzipSignature(ReadOnlySpan<Byte> Header)
            => Header.Length >= 2 && Header[0] == 0x1F && Header[1] == 0x8B;

        private static Boolean IsTarSignature(ReadOnlySpan<Byte> Header)
            => Header.Length >= 262 &&
               Header[257] == (Byte) 'u' &&
               Header[258] == (Byte) 's' &&
               Header[259] == (Byte) 't' &&
               Header[260] == (Byte) 'a' &&
               Header[261] == (Byte) 'r';

        private static Boolean LooksLikeTarInsideGzip(Stream  RawStream,
                                                      String  FileName)
        {

            using var gzip   = new GZipStream(RawStream, CompressionMode.Decompress, leaveOpen: true);
            Span<Byte> block = stackalloc Byte[512];
            var read         = ReadFully(gzip, block);

            if (IsTarSignature(block[..read]))
                return true;

            return read == 512 &&
                   (FileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                    FileName.EndsWith(".tgz",    StringComparison.OrdinalIgnoreCase));

        }

        private static (List<ArchiveEntryInfo> Entries, Boolean Truncated) ListTarEntries(Stream Source)
        {

            var entries    = new List<ArchiveEntryInfo>();
            var truncated  = false;

            using var tar  = new TarReader(Source, leaveOpen: true);
            TarEntry? entry;

            while ((entry = tar.GetNextEntry(copyData: false)) is not null)
            {

                if (entry.EntryType is TarEntryType.Directory)
                    continue;

                var normalized = NormalizeArchivePath(entry.Name);

                if (String.IsNullOrEmpty(normalized))
                    continue;

                if (entries.Count >= MaxListedEntries)
                {
                    truncated = true;
                    break;
                }

                entries.Add(new ArchiveEntryInfo(normalized,
                                                 entry.Length,
                                                 CompressedSize: null,
                                                 Modified:       entry.ModificationTime.Year > 1970 ? entry.ModificationTime : null));

            }

            return (entries, truncated);

        }

        public static String NormalizeArchivePath(String Path)

            => String.Join('/',
                           (Path ?? "").
                               Replace('\\', '/').
                               Split('/', StringSplitOptions.RemoveEmptyEntries).
                               Where(part => part is not "." and not ".."));

        private static FileStream OpenSharedRead(String FilePath)

            => new (FilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete,
                    64 * 1024,
                    FileOptions.SequentialScan);

        private static Int32 ReadFully(Stream      Source,
                                       Span<Byte>  Buffer)
        {
            var total = 0;
            while (total < Buffer.Length)
            {
                var read = Source.Read(Buffer[total..]);
                if (read == 0)
                    break;
                total += read;
            }
            return total;
        }

        #endregion

        #region (private class) BoundedReadStream

        /// <summary>
        /// Caps how many bytes may be decompressed from an untrusted archive
        /// stream, stopping zip/gzip bombs cleanly.
        /// </summary>
        private sealed class BoundedReadStream(Stream  Inner,
                                               Int64   MaxBytes) : Stream
        {

            private Int64 totalRead;

            public override Boolean CanRead   => true;
            public override Boolean CanSeek   => false;
            public override Boolean CanWrite  => false;
            public override Int64   Length    => throw new NotSupportedException();
            public override Int64   Position  { get => totalRead; set => throw new NotSupportedException(); }

            public override Int32 Read(Byte[] Buffer, Int32 Offset, Int32 Count)
                => Read(Buffer.AsSpan(Offset, Count));

            public override Int32 Read(Span<Byte> Buffer)
            {

                if (totalRead >= MaxBytes)
                    throw new InvalidDataException($"Decompressed stream exceeds the {LogServerNode.SizeOf(MaxBytes)} inspection limit.");

                var allowed = (Int32) Math.Min(Buffer.Length, MaxBytes - totalRead);
                var read    = Inner.Read(Buffer[..allowed]);
                totalRead  += read;

                return read;

            }

            public override void Flush() { }
            public override Int64 Seek(Int64 Offset, SeekOrigin Origin) => throw new NotSupportedException();
            public override void SetLength(Int64 Value) => throw new NotSupportedException();
            public override void Write(Byte[] Buffer, Int32 Offset, Int32 Count) => throw new NotSupportedException();

            protected override void Dispose(Boolean Disposing)
            {
                if (Disposing)
                    Inner.Dispose();
                base.Dispose(Disposing);
            }

        }

        #endregion

    }

}
