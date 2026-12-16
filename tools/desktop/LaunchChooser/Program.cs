using System.Diagnostics;
using System.Runtime.InteropServices;

// Benchmark-only entry point. Publish in a child directory of the isolated Studio release.
// No account, playback, input, settings or add-on code belongs in this process.
internal static unsafe class LaunchChooser
{
    private const int Studio = 101, Player = 102;
    private const uint AllowCancel = 8, CommandLinks = 16, CloseButton = 32;
    private const string Caption = "AccessRelay Studio preview";

    [STAThread]
    private static int Main(string[] args)
    {
        // Never fall through to the regular profile when invoked with malformed fixture arguments.
        if (args.Length != 0 && (args is not ["--ui-verification-data", var path] ||
            !Path.IsPathFullyQualified(path) || !Directory.Exists(path))) return 2;
        string folder = Path.GetFullPath("..", AppContext.BaseDirectory);
        string application = Path.Combine(folder, "AccessRelayStudio.exe");
        if (!File.Exists(application)) return Failure("Place the launcher inside the Studio release folder.");
        int choice = 0;
        fixed (char* title = Caption, prompt = "Choose a workspace", open = "Open Studio", player = "Xbox Remote Play")
        {
            Button* buttons = stackalloc Button[2];
            buttons[0] = new() { Id = Studio, Label = open };
            buttons[1] = new() { Id = Player, Label = player };
            var config = new Dialog
            {
                Size = (uint)sizeof(Dialog), Title = title, Instruction = prompt, Flags = AllowCancel | CommandLinks,
                CommonButtons = CloseButton, Count = 2, Buttons = buttons, DefaultButton = Studio
            };
            if (TaskDialogIndirect(&config, &choice, null, null) < 0) return Failure("Windows could not open the workspace chooser.");
        }
        if (choice is not (Studio or Player)) return 0;
        try
        {
            var start = new ProcessStartInfo(application) { WorkingDirectory = folder, UseShellExecute = false };
            foreach (string argument in args) start.ArgumentList.Add(argument);
            if (choice == Player) start.ArgumentList.Add("--native-home");
            using var child = Process.Start(start);
            return child is null ? Failure("Studio could not start.") : 0;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { return Failure("Studio could not start. Check the release folder and try again."); }
    }

    private static int Failure(string message)
    {
        MessageBoxW(0, message, Caption, 0x10);
        return 1;
    }

    // The Windows SDK packs TASKDIALOG_BUTTON and TASKDIALOGCONFIG at one byte in commctrl.h.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Button { public int Id; public char* Label; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Dialog
    {
        public uint Size;
        public nint Owner, Instance;
        public uint Flags, CommonButtons;
        public char* Title;
        public nint Icon;
        public char* Instruction;
        public nint Content;
        public uint Count;
        public Button* Buttons;
        public int DefaultButton;
        public uint RadioCount;
        public nint RadioButtons;
        public int DefaultRadio;
        public nint Verification, Expanded, ExpandLabel, CollapseLabel, FooterIcon, Footer, Callback, CallbackData;
        public uint Width;
    }

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern int TaskDialogIndirect(Dialog* dialog, int* button, int* radio, int* verified);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string message, string caption, uint flags);
}
