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

using org.GraphDefined.Vanaheimr.CLI;
using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.WWCP.Node.Web;

#endregion

namespace cloud.charging.open.LogServer.CommandLine
{

    /// <summary>
    /// The accounts files are uploaded under: listed, made, given a new
    /// password, and taken away.
    /// </summary>
    /// <param name="CLI">The command line of the log server to ask.</param>
    public class UploadersCommand(LogServerCLI CLI) : ACLICommand<LogServerCLI>(CLI),
                                                      ICLICommand
    {

        #region Data

        /// <summary>
        /// The name this is typed as.
        /// </summary>
        public static readonly String CommandName = "uploaders";

        private static readonly String[] Add       = [ "add" ];
        private static readonly String[] Stations  = [ "stations", "station" ];
        private static readonly String[] Disable   = [ "disable", "pause" ];
        private static readonly String[] Enable    = [ "enable", "resume" ];
        private static readonly String[] Password  = [ "password" ];
        private static readonly String[] Remove    = [ "remove", "delete" ];

        #endregion

        #region Suggest(Arguments)

        public override IEnumerable<SuggestionResponse> Suggest(String[] Arguments)
        {

            if (Arguments.Length == 1)
                return CommandName.StartsWith(Arguments[0], StringComparison.OrdinalIgnoreCase)
                           ? [ SuggestionResponse.CommandCompleted(CommandName) ]
                           : [];

            if (Arguments.Length == 2)
                return new[] { "add", "stations", "disable", "enable", "password", "remove" }.
                           Where (sub => sub.StartsWith(Arguments[1], StringComparison.OrdinalIgnoreCase)).
                           Select(sub => SuggestionResponse.ParameterCompleted($"{CommandName} {sub}"));

            // The uploaders there are, for the one to change.
            if (Arguments.Length == 3 &&
                (Is(Arguments[1], Stations) || Is(Arguments[1], Disable) || Is(Arguments[1], Enable) || Is(Arguments[1], Password) || Is(Arguments[1], Remove)))
            {
                var candidates = cli.LogServer.UploaderAccounts.
                                     Where(user => Is(Arguments[1], Disable) ? !user.IsDisabled
                                                 : Is(Arguments[1], Enable)  ?  user.IsDisabled
                                                 : true).
                                     ToList();

                if (candidates.Count == 0)
                    candidates = [.. cli.LogServer.UploaderAccounts];

                return candidates.
                           Select(user => user.Id.ToString()).
                           Where (name => name.StartsWith(Arguments[2], StringComparison.OrdinalIgnoreCase)).
                           Select(name => SuggestionResponse.ParameterCompleted($"{CommandName} {Arguments[1]} {name}"));
            }

            if (Arguments.Length == 4 && Is(Arguments[1], Stations))
                return new[] { "own", "any" }.
                           Concat(cli.LogServer.Uploads.ChargingStations.Select(one => one.Name)).
                           Distinct(StringComparer.OrdinalIgnoreCase).
                           Where (choice => choice.StartsWith(Arguments[3], StringComparison.OrdinalIgnoreCase)).
                           Select(choice => SuggestionResponse.ParameterCompleted($"{CommandName} {Arguments[1]} {Arguments[2]} {choice}"));

            return [];

        }

        #endregion

        #region Execute(Arguments, CancellationToken)

        public override async Task<String[]> Execute(String[]           Arguments,
                                                     CancellationToken  CancellationToken)
        {

            if (Arguments.Length == 1)
                return Listed();

            if (Is(Arguments[1], Add))
            {

                var rest        = Arguments[2..];
                var anyStation  = rest.Any(arg => arg.Equals("--any-station", StringComparison.OrdinalIgnoreCase));
                var positional  = rest.Where(arg => !arg.Equals("--any-station", StringComparison.OrdinalIgnoreCase)).ToArray();

                if (positional.Length < 1)
                    return [ $"{CommandName} add <name> [--any-station] [<what it is called>] - e.g. '{CommandName} add CS001 Charging station in the yard'" ];

                if (!cli.MayDo(Permission.Edit(LogServerAccess.Uploaders), CommandName, out var refused))
                    return [ refused ];

                return Said(await cli.LogServer.AddUploader(positional[0],
                                                            positional.Length > 1 ? String.Join(' ', positional[1..]) : null,
                                                            cli.Caller.ToString(),
                                                            AnyStation: anyStation));

            }

            if (Is(Arguments[1], Stations))
            {

                if (Arguments.Length < 4)
                    return [ $"{CommandName} stations <name> own | any | <station1> [<station2> ...]" ];

                if (!cli.MayDo(Permission.Edit(LogServerAccess.Uploaders), CommandName, out var refused))
                    return [ refused ];

                var target = Arguments[2];

                if (Arguments.Length == 4 &&
                    (Arguments[3].Equals("own",  StringComparison.OrdinalIgnoreCase) ||
                     Arguments[3].Equals("self", StringComparison.OrdinalIgnoreCase)))
                {
                    return Said(await cli.LogServer.SetUploaderStations(target, AnyStation: false, AllowedStations: [], cli.Caller.ToString()));
                }

                if (Arguments.Length == 4 &&
                    (Arguments[3].Equals("any", StringComparison.OrdinalIgnoreCase) ||
                     Arguments[3] == "*"))
                {
                    return Said(await cli.LogServer.SetUploaderStations(target, AnyStation: true, AllowedStations: [], cli.Caller.ToString()));
                }

                var stations = Arguments[3..].
                                   SelectMany(arg => arg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).
                                   Where     (s => s.Length > 0).
                                   ToArray();

                if (stations.Length == 0)
                    return [ $"{CommandName} stations <name> own | any | <station1> [<station2> ...]" ];

                return Said(await cli.LogServer.SetUploaderStations(target, AnyStation: false, AllowedStations: stations, cli.Caller.ToString()));

            }

            if (Is(Arguments[1], Disable) || Is(Arguments[1], Enable))
            {

                if (Arguments.Length != 3)
                    return [ $"{CommandName} {Arguments[1]} <name>" ];

                if (!cli.MayDo(Permission.Edit(LogServerAccess.Uploaders), CommandName, out var refused))
                    return [ refused ];

                return Said(await cli.LogServer.SetUploaderDisabled(Arguments[2],
                                                                    Disabled:  Is(Arguments[1], Disable),
                                                                    By:        cli.Caller.ToString(),
                                                                    ByUserId:  cli.Caller.Account?.Id));

            }

            if (Is(Arguments[1], Password) || Is(Arguments[1], Remove))
            {

                if (Arguments.Length != 3)
                    return [ $"{CommandName} {Arguments[1]} <name>" ];

                if (!cli.MayDo(Permission.Edit(LogServerAccess.Uploaders), CommandName, out var refused))
                    return [ refused ];

                return Said(Is(Arguments[1], Password)
                                ? await cli.LogServer.NewUploaderPassword(Arguments[2], cli.Caller.ToString())
                                : await cli.LogServer.RemoveUploader     (Arguments[2], cli.Caller.ToString()));

            }

            return [ Help() ];

        }

        #endregion


        #region (private) Listed()

        private String[] Listed()
        {

            if (!cli.MayDo(Permission.Read(LogServerAccess.Uploaders), CommandName, out var refused))
                return [ refused ];

            var uploaders  = cli.LogServer.UploaderAccounts;

            if (uploaders.Count == 0)
                return [ $"There is no uploader. '{CommandName} add <name>' makes one." ];

            var uploaded   = cli.LogServer.Uploads.Uploaders.ToDictionary(one => one.Name, StringComparer.OrdinalIgnoreCase);

            return [
                       $"{uploaders.Count} uploader(s):",
                       .. uploaders.Select(user => {

                              var id         = user.Id.ToString();
                              var scope      = cli.LogServer.GetUploaderStationScope(id);
                              var scopeCore  = scope.AnyStation
                                                   ? "any station"
                                                   : scope.Stations.Count > 0
                                                         ? $"stations: {String.Join(", ", scope.Stations)}"
                                                         : "own station";
                              var scopeText  = user.IsDisabled
                                                   ? $"[paused, {scopeCore}]"
                                                   : $"[{scopeCore}]";

                              return uploaded.TryGetValue(id, out var made)
                                         ? $"    {id,-24} {user.Name.FirstText(),-28} {scopeText,-26} {made.Uploads} upload(s), the last at {made.Last.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z"
                                         : $"    {id,-24} {user.Name.FirstText(),-28} {scopeText,-26} nothing uploaded yet";

                          })
                   ];

        }

        #endregion

        #region (private static) Said(Change)

        private static String[] Said(UploaderChange Change)

            => Change.Password is not null
                   ? [ Change.Said,
                       $"Its password, shown this once: {Change.Password}" ]
                   : [ Change.Said ];

        #endregion

        #region (private static) Is(Text, Words)

        private static Boolean Is(String Text, String[] Words)

            => Words.Any(word => word.Equals(Text, StringComparison.OrdinalIgnoreCase));

        #endregion

        #region Help()

        public override String Help()

            => $"{CommandName} [add <name> [--any-station] [<what it is called>] | stations <name> own|any|<station...> | disable <name> | enable <name> | password <name> | remove <name>] - " +
                "the accounts files are uploaded under: listed, made, bound to charging stations, paused or enabled, given a new password, taken away";

        #endregion

    }

}
