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

using org.GraphDefined.Vanaheimr.CLI;

using cloud.charging.open.protocols.WWCP.Node.Web;

#endregion

namespace cloud.charging.open.LogServer.CommandLine
{

    /// <summary>
    /// The newest uploads - of every charging station, or of one - and an
    /// upload taken away.
    /// </summary>
    /// <param name="CLI">The command line of the log server to ask.</param>
    public class UploadsCommand(LogServerCLI CLI) : ACLICommand<LogServerCLI>(CLI),
                                                    ICLICommand
    {

        #region Data

        /// <summary>
        /// The name this is typed as.
        /// </summary>
        public static readonly String CommandName = "uploads";

        /// <summary>
        /// How many uploads are listed.
        /// </summary>
        public const Int32 Listed = 20;

        private static readonly String[] Remove = [ "remove", "delete" ];
        private static readonly String[] Search = [ "search", "find" ];

        #endregion

        #region Suggest(Arguments)

        public override IEnumerable<SuggestionResponse> Suggest(String[] Arguments)
        {

            if (Arguments.Length == 1)
                return CommandName.StartsWith(Arguments[0], StringComparison.OrdinalIgnoreCase)
                           ? [ SuggestionResponse.CommandCompleted(CommandName) ]
                           : [];

            // The charging stations there are, "search", and "remove".
            if (Arguments.Length == 2)
                return cli.LogServer.Uploads.ChargingStations.
                           Select(one => one.Name).
                           Append("search").
                           Append("remove").
                           Where (name => name.StartsWith(Arguments[1], StringComparison.OrdinalIgnoreCase)).
                           Select(name => SuggestionResponse.ParameterCompleted($"{CommandName} {name}"));

            if (Arguments.Length == 3 && Remove.Any(word => word.Equals(Arguments[1], StringComparison.OrdinalIgnoreCase)))
                return new[] { "station", "olderThan" }.
                           Where (name => name.StartsWith(Arguments[2], StringComparison.OrdinalIgnoreCase)).
                           Select(name => SuggestionResponse.ParameterCompleted($"{CommandName} {Arguments[1]} {name}"));

            return [];

        }

        #endregion

        #region Execute(Arguments, CancellationToken)

        public override Task<String[]> Execute(String[]           Arguments,
                                               CancellationToken  CancellationToken)
        {

            if (Arguments.Length >= 2 && Remove.Any(word => word.Equals(Arguments[1], StringComparison.OrdinalIgnoreCase)))
                return Task.FromResult(Removed(Arguments));

            if (Arguments.Length >= 2 && Search.Any(word => word.Equals(Arguments[1], StringComparison.OrdinalIgnoreCase)))
                return Task.FromResult(Searched(Arguments));

            if (Arguments.Length > 2)
                return Task.FromResult<String[]>([ Help() ]);

            if (!cli.MayDo(Permission.Read(LogServerAccess.Uploads), CommandName, out var refused))
                return Task.FromResult<String[]>([ refused ]);

            var station  = Arguments.Length == 2 ? Arguments[1] : null;
            var uploads  = cli.LogServer.Uploads.Query(new UploadQuery(ChargingStation: station, Take: Listed), out var total);

            if (total == 0)
                return Task.FromResult<String[]>([ station is not null
                                                       ? $"Nothing was uploaded of '{station}'."
                                                       : "Nothing was uploaded yet." ]);

            return Task.FromResult<String[]>([
                       total > uploads.Count
                           ? $"The newest {uploads.Count} of {total} upload(s){(station is not null ? $" of '{station}'" : "")}:"
                           : $"{total} upload(s){(station is not null ? $" of '{station}'" : "")}, the newest first:",
                       .. uploads.Select(Line)
                   ]);

        }

        #endregion

        #region (private) Searched(Arguments) / Removed(Arguments)

        private String[] Searched(String[] Arguments)
        {

            if (Arguments.Length < 3)
                return [ $"{CommandName} search <text> - e.g. '{CommandName} search crash.log'" ];

            if (!cli.MayDo(Permission.Read(LogServerAccess.Uploads), CommandName, out var refused))
                return [ refused ];

            var text     = String.Join(' ', Arguments.Skip(2)).Trim();
            var uploads  = cli.LogServer.Uploads.Query(new UploadQuery(Search: text, Take: Listed), out var total);

            if (total == 0)
                return [ $"No upload matches '{text}'." ];

            return [
                       total > uploads.Count
                           ? $"The newest {uploads.Count} of {total} upload(s) matching '{text}':"
                           : $"{total} upload(s) matching '{text}', the newest first:",
                       .. uploads.Select(Line)
                   ];

        }

        private String[] Removed(String[] Arguments)
        {

            if (Arguments.Length < 3)
                return [ $"{CommandName} remove <number> [<number>...] | station <charging station> | olderThan <days>" ];

            if (!cli.MayDo(Permission.Edit(LogServerAccess.Uploads), CommandName, out var refused))
                return [ refused ];

            if (Arguments[2].Equals("station", StringComparison.OrdinalIgnoreCase))
            {

                if (Arguments.Length != 4 || String.IsNullOrWhiteSpace(Arguments[3]))
                    return [ $"{CommandName} remove station <charging station> - e.g. '{CommandName} remove station CS001'" ];

                var station = Arguments[3].Trim();

                if (!cli.LogServer.Uploads.RemoveWhere(u => String.Equals(u.ChargingStation, station, StringComparison.OrdinalIgnoreCase), out var removedStation, out var stationError))
                    return [ $"Nothing was removed, since it could not be saved: {stationError}" ];

                if (removedStation.Count == 0)
                    return [ $"There are no uploads of '{station}'." ];

                var freed = removedStation.Sum(one => one.Size);
                cli.LogServer.Log.Notice($"'{cli.Caller}' removed {removedStation.Count} upload(s) ({LogServerNode.SizeOf(freed)}) of '{station}'.", "logserver", "uploads");

                return [ $"{removedStation.Count} upload(s) ({LogServerNode.SizeOf(freed)}) of '{station}' were removed, and their files with them." ];

            }

            if (Arguments[2].Equals("olderThan", StringComparison.OrdinalIgnoreCase))
            {

                if (Arguments.Length != 4 ||
                    !Int32.TryParse(Arguments[3], NumberStyles.None, CultureInfo.InvariantCulture, out var days) ||
                    days is < 1 or > LogServerSettings.LongestRetentionDays)
                {
                    return [ $"{CommandName} remove olderThan <days> - e.g. '{CommandName} remove olderThan 30'" ];
                }

                var cutoff = cli.LogServer.TimeProvider.GetUtcNow() - TimeSpan.FromDays(days);

                if (!cli.LogServer.Uploads.RemoveWhere(u => u.Timestamp < cutoff, out var removedOld, out var oldError))
                    return [ $"Nothing was removed, since it could not be saved: {oldError}" ];

                if (removedOld.Count == 0)
                    return [ $"There are no uploads older than {days} day(s)." ];

                var freed = removedOld.Sum(one => one.Size);
                cli.LogServer.Log.Notice($"'{cli.Caller}' removed {removedOld.Count} upload(s) ({LogServerNode.SizeOf(freed)}) older than {days} day(s).", "logserver", "uploads");

                return [ $"{removedOld.Count} upload(s) ({LogServerNode.SizeOf(freed)}) older than {days} day(s) were removed, and their files with them." ];

            }

            if (Arguments.Length == 3)
            {

                if (!UInt64.TryParse(Arguments[2], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    return [ $"{CommandName} remove <number> [<number>...] | station <charging station> | olderThan <days>" ];

                if (!cli.LogServer.Uploads.Remove(id, out var removed, out var error) || removed is null)
                    return [ $"There is no upload {id}." ];

                if (error is not null)
                    return [ $"Nothing was removed, since it could not be saved: {error}" ];

                cli.LogServer.Log.Notice($"'{cli.Caller}' removed upload {removed.Id}: '{removed.FileName}' of '{removed.ChargingStation}'.", "logserver", "uploads");

                return [ $"Upload {removed.Id} - '{removed.FileName}' of '{removed.ChargingStation}' - was removed, and its file with it." ];

            }

            var ids = new List<UInt64>(Arguments.Length - 2);

            for (var i = 2; i < Arguments.Length; i++)
            {
                if (!UInt64.TryParse(Arguments[i], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId) || parsedId < 1)
                    return [ $"'{Arguments[i]}' is no upload number. Usage: {CommandName} remove <number> [<number>...]" ];
                ids.Add(parsedId);
            }

            if (!cli.LogServer.Uploads.RemoveMany(ids, out var removedMany, out var manyError))
                return [ $"Nothing was removed, since it could not be saved: {manyError}" ];

            if (removedMany.Count == 0)
                return [ "None of those upload numbers exist." ];

            var freedBytes = removedMany.Sum(one => one.Size);
            cli.LogServer.Log.Notice($"'{cli.Caller}' removed {removedMany.Count} upload(s) ({LogServerNode.SizeOf(freedBytes)}).", "logserver", "uploads");

            return [ $"{removedMany.Count} upload(s) ({LogServerNode.SizeOf(freedBytes)}) were removed, and their files with them." ];

        }

        #endregion


        #region (static) Line(Upload)

        /// <summary>
        /// One upload as the command line lists it.
        /// </summary>
        public static String Line(UploadEvent Upload)

            => $"    {Upload.Id,6}  {Upload.Timestamp.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z  {Upload.Protocol,-4}  " +
               $"{Upload.ChargingStation,-20} {Upload.FileName,-32} {LogServerNode.SizeOf(Upload.Size),10}  by {Upload.Uploader} from {Upload.RemoteAddress}";

        #endregion

        #region Help()

        public override String Help()

            => $"{CommandName} [<charging station> | search <text> | remove <number>... | remove station <name> | remove olderThan <days>] - " +
               $"the newest {Listed} uploads, filtered or searched, or uploads taken away";

        #endregion

    }

}
