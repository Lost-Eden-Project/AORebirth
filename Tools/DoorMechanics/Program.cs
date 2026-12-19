// door-mechanics.json for the website's door editor (the site reads Dynels.dat but does not decode descriptors).
//
//   dotnet run --project Tools/DoorMechanics -- --out <file>
//
// Reads every Playfields/<id>/Dynels.dat of the runtime GameData (AO_REBIRTH_GAMEDATA_PATH, through the override folder)
// without any teleport route applied, and writes each playfield's statels that move characters, with what they do on
// their own, exactly as the zone's door_list tool reports them:
//   { "gameData": "<GameData commit, else the UTC date read>",
//     "playfields": { "800": [ ["Door", "C0170320", [ {"kind": "walk-in", ...} ]], ... ], ... } }
// Rerun after a Dynels.dat change. The output describes private GameData: never commit it to the public repository.
namespace DoorMechanics;

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

using AODB.Common.RDBObjects;

using AORebirth.Core.GameData;

using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.WorldSimulation;

static class Program
{
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    static int Main(string[] args)
    {
        string output = "door-mechanics.json";
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--out" && i + 1 < args.Length)
                output = args[++i];
            else
            {
                Console.Error.WriteLine("usage: DoorMechanics [--out <file>]");
                return 2;
            }
        }

        var data = new GameDataStore(new QuietLogger());
        string playfieldsRoot = Path.Combine(data.RootPath, GameDataPaths.PlayfieldsFolderName);
        if (!Directory.Exists(playfieldsRoot))
        {
            Console.Error.WriteLine("No Playfields folder under the GameData root " + data.RootPath
                + "; set AO_REBIRTH_GAMEDATA_PATH to the private GameData.");
            return 1;
        }

        var ids = Directory.EnumerateDirectories(playfieldsRoot)
            .Select(Path.GetFileName)
            .Select(name => int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? id : 0)
            .Where(id => id > 0)
            .Order()
            .ToList();

        var playfields = new SortedDictionary<int, List<object[]>>();
        int statels = 0;
        int unreadable = 0;
        foreach (int id in ids)
        {
            PlayfieldDynels? unrouted;
            try
            {
                unrouted = data.ReadUnroutedPlayfieldDynels(id);
            }
            catch (InvalidDataException exception)
            {
                unreadable++;
                Console.Error.WriteLine("playfield " + id.ToString(CultureInfo.InvariantCulture) + ": " + exception.Message);
                continue;
            }

            List<DoorTransfer> doors = DoorTransfers.Describe(id, unrouted, [], allDoors: false);
            if (doors.Count == 0)
                continue;
            playfields[id] = doors.Select(door => new object[] { door.Type, door.Instance, door.Mechanics }).ToList();
            statels += doors.Count;
        }

        var file = new
        {
            gameData = GameDataVersion(data.RootPath),
            playfields = playfields.ToDictionary(pair => pair.Key.ToString(CultureInfo.InvariantCulture), pair => pair.Value)
        };
        File.WriteAllText(output, JsonSerializer.Serialize(file, JsonOptions) + "\n");
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "{0}: {1} statels on {2} of {3} playfields ({4} unreadable) from {5}",
            Path.GetFullPath(output), statels, playfields.Count, ids.Count, unreadable, file.gameData));
        return unreadable == 0 ? 0 : 1;
    }

    /// <summary>The GameData checkout's commit (LostEden_GameData), with "+dirty" when it has local changes; else the date.</summary>
    static string GameDataVersion(string root)
    {
        string? head = Git(root, "rev-parse HEAD");
        if (head == null)
            return DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string? status = Git(root, "status --porcelain -- Playfields");
        return string.IsNullOrWhiteSpace(status) ? head : head + "+dirty";
    }

    static string? Git(string root, string arguments)
    {
        try
        {
            using var git = Process.Start(new ProcessStartInfo("git", "-C \"" + root + "\" " + arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (git == null)
                return null;
            string text = git.StandardOutput.ReadToEnd().Trim();
            git.WaitForExit();
            return git.ExitCode == 0 ? text : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    sealed class QuietLogger : IZoneLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) => Console.Error.WriteLine("[error] " + message);
        public void Error(Exception exception, string message) => Console.Error.WriteLine("[error] " + message + " " + exception.Message);
        public IZoneLogger CreateForPlayfield(int playfieldId) => this;
    }
}
