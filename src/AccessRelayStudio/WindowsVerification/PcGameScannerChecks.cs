using AccessRelayStudio.Desktop;

internal static class PcGameScannerChecks
{
    internal static void Run()
    {
        string root = Directory.CreateTempSubdirectory("studio-pc-games-").FullName;
        try
        {
            void Put(string path, string text = "x")
            { string full = Path.Combine(root, path); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllText(full, text); }
            static string Record(int id, string name, string folder, int state) =>
                $"\"AppState\"\n{{\n\t\"appid\"\t\t\"{id}\"\n\t\"name\"\t\t\"{name}\"\n\t\"StateFlags\"\t\t\"{state}\"\n\t\"installdir\"\t\t\"{folder}\"\n}}";
            IReadOnlyList<PcGame> Scan(string path) => PcGameScanner.Scan(Path.Combine(root, path), Path.Combine(root, "Records"), default);

            Put("Steam/steamapps/appmanifest_10.acf", Record(10, "Example Racer", "Racer", 4));
            Put("Steam/steamapps/appmanifest_11.acf", Record(11, "Still Downloading", "Later", 1026));
            Put("Steam/steamapps/appmanifest_12.acf", Record(12, "Outside", "../../Mixed", 4));
            Put("Steam/steamapps/appmanifest_228980.acf", Record(228980, "Steamworks Common Redistributables", "Racer", 4));
            Put("Steam/steamapps/common/Racer/racer.exe"); Put("Steam/steamapps/common/Later/later.exe"); Put("Steam/steamapps/common/Leftover/old.exe");
            foreach (string choice in new[] { "Steam", "Steam/steamapps", "Steam/steamapps/common", "Steam/steamapps/common/Racer" })
                Check(Scan(choice) is [{ Name: "Example Racer", Store: "Steam", Start: "steam://rungameid/10" }], "Steam games are wrong for " + choice);

            Put("Mixed/Space Trip/unins000.exe", new string('x', 90)); Put("Mixed/Space Trip/UnityCrashHandler64.exe", new string('x', 90));
            Put("Mixed/Space Trip/SpaceTrip.exe"); Put("Mixed/Space Trip/_CommonRedist/vcredist.exe", new string('x', 90));
            Put("Mixed/Deep Game/Binaries/Win64/Deep-Shipping.exe"); Put("Mixed/Only Setup/setup.exe"); Put("Mixed/Music/song.mp3");
            Put("Mixed/Store Game/play.exe"); Put("Mixed/Editor/editor.exe");
            Put("Mixed/Pc Pass/Content/MicrosoftGame.config", "<Game><Identity Name=\"Maker.Pass\" Publisher=\"CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US\"/>"
                + "<ExecutableList><Executable Name=\"pass.exe\" Id=\"Game\"/></ExecutableList><ShellVisuals DefaultDisplayName=\"Pass Game\"/></Game>");
            string Epic(string folder, string name, string kind, string app) => System.Text.Json.JsonSerializer.Serialize(new
            { InstallLocation = Path.Combine(root, "Mixed", folder), DisplayName = name, AppCategories = new[] { kind }, CatalogNamespace = "space", CatalogItemId = "item", AppName = app, LaunchExecutable = "play.exe" });
            Put("Records/a.item", Epic("Store Game", "Epic Example", "games", "App1")); Put("Records/b.item", Epic("Editor", "Editor", "engines", "App2"));
            Put("Records/c.item", "{ damaged");
            var mixed = Scan("Mixed");
            Check(string.Join("|", mixed.Select(game => game.Name)) == "Deep Game|Epic Example|Pass Game|Space Trip", "Folder scan found: " + string.Join("|", mixed.Select(game => game.Name)));
            Check(mixed[0].Program!.EndsWith("Deep-Shipping.exe") && mixed[3] is { Store: null } trip && trip.Start.EndsWith("SpaceTrip.exe"), "The wrong program would start.");
            Check(mixed[1].Start == "com.epicgames.launcher://apps/space%3Aitem%3AApp1?action=launch&silent=true", "Epic start address is wrong.");
            Check(mixed[2] is { Store: "Xbox app", Start: "shell:AppsFolder\\Maker.Pass_8wekyb3d8bbwe!Game" }, "Xbox app start address is wrong.");
            Check(Scan("Mixed/Space Trip") is [{ Name: "Space Trip" }], "A single game folder was split up.");
            Check(Scan("Mixed/Deep Game") is [{ Name: "Deep Game" }], "A game with a Binaries folder was split up.");
            Put("Records/e.item", Epic("Store Game", "Unsafe", "games", "a&b c"));
            Check(Scan("Mixed").All(game => !game.Start.Contains("a&b")), "An unchecked launcher identifier was used.");
            Console.WriteLine("PASS PC game folders: Steam, Epic, Xbox app, single folders, support programs and damaged records.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
