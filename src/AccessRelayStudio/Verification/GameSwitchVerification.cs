using AccessRelayStudio.Core;

internal static class GameSwitchVerification
{
    internal static void Run()
    {
        static void Check(bool condition)
        {
            if (!condition) throw new Exception("Adaptive input check failed.");
        }
        static void Reject(GameSwitchSettings value)
        {
            try { value.Validate(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Invalid switch mapping accepted.");
        }

        var id = new string('A', 64);
        var settings = new GameSwitchSettings
        {
            Enabled = true, DeviceId = id,
            Bindings = [new("Space", ControlId.A), new("F13", ControlId.LeftTrigger),
                new("NumpadEnter", ControlId.DPadDown), new("F24", ControlId.A)]
        };
        Reject(settings with { Bindings = [] });
        Reject(settings with { Bindings = [new("F9", ControlId.A)] });
        Reject(settings with { Bindings = [new("Space", ControlId.SmallLeft)] });
        Reject(settings with { Bindings = [new("Space", (ControlId)7)] });
        Reject(settings with { Bindings = settings.Bindings.Add(new("Space", ControlId.B)) });
        Reject(settings with { DeviceId = "invalid" });
        var input = new GameSwitchInput();
        input.SetDevices(new() { [1] = id, [2] = new string('B', 64) });
        int space = GameSwitchInput.KeyIndex(0x20, false);
        int f13 = GameSwitchInput.KeyIndex(0x7C, false);
        int f24 = GameSwitchInput.KeyIndex(0x87, false);
        int enter = GameSwitchInput.KeyIndex(0x0D, true);
        Check(enter != GameSwitchInput.KeyIndex(0x0D, false));
        input.SetEditorActive(true);
        var pending = input.DetectAsync(default);
        foreach (ushort key in new ushort[] { 0x41, 0x77, 0x78, 0x1B, 0x09 })
            input.KeyEvent(1, GameSwitchInput.KeyIndex(key, false), false);
        input.KeyEvent(3, space, false);
        Check(!pending.IsCompleted);
        input.KeyEvent(1, space, false);
        Check(pending.GetAwaiter().GetResult() == new GameSwitchPress(id, "Space"));
        Check(!input.Sample().Connected);
        var cancel = input.DetectAsync(default);
        input.SetEditorActive(false);
        Check(cancel.GetAwaiter().GetResult() == null);
        input.Configure(settings);
        input.KeyEvent(2, space, false);
        Check(input.Sample() is (true, 0, _));
        input.KeyEvent(1, space, false);
        input.KeyEvent(1, space, true);
        Check(input.Sample().Mask == (uint)ControlId.A && input.Sample().Mask == 0);
        input.KeyEvent(1, space, false);
        input.KeyEvent(1, f24, false);
        input.KeyEvent(1, f13, false);
        input.KeyEvent(1, enter, false);
        var pad = new ControllerState((ushort)(ControlId.DPadUp | ControlId.B), 20, 42, 100, -300, 78, 45);
        Check(GameSwitchInput.Merge(pad, input.Sample().Mask) ==
            (pad with { Buttons = (ushort)(ControlId.A | ControlId.B), LeftTrigger = 255 }));
        input.KeyEvent(1, space, true);
        Check((input.Sample().Mask & (uint)ControlId.A) != 0);
        input.SetEditorActive(true);
        input.KeyEvent(1, space, false);
        input.SetEditorActive(false);
        input.KeyEvent(1, space, false);
        Check(input.Sample().Mask == 0);
        input.KeyEvent(1, space, true);
        input.KeyEvent(1, space, false);
        var before = input.Sample();
        Check(before.Mask == (uint)ControlId.A);
        input.SetDevices([]);
        Check(input.Sample() is (false, 0, _));
        input.SetDevices(new() { [3] = id });
        input.KeyEvent(3, space, false);
        var after = input.Sample();
        Check(after.Connected && after.Version != before.Version && after.Mask == 0);
        input.KeyEvent(3, space, true);
        input.KeyEvent(3, space, false);
        Check(input.Sample().Mask == (uint)ControlId.A);
        input.Configure(settings with { Enabled = false });
        Check(input.Sample() is (false, 0, _));

        string directory = Path.Combine(Path.GetTempPath(), $"AccessRelay.Switches.{Guid.NewGuid():N}");
        try
        {
            var store = new ProfileStore(directory);
            store.SaveGameSwitches(settings);
            var restored = new ProfileStore(directory).LoadGameSwitches();
            Check(!restored.Enabled && restored.DeviceId == id && restored.Bindings.SequenceEqual(settings.Bindings));
            File.WriteAllText(Path.Combine(directory, "game-switches.json"), "{\"bindings\":null}");
            Check(store.LoadGameSwitches().Bindings.IsEmpty);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
