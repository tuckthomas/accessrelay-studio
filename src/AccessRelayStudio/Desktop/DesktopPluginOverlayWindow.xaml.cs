using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Core;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace AccessRelayStudio.Desktop;

public sealed partial class DesktopPluginOverlayWindow : Window
{
    private const uint SubclassId = 0x6091;
    private readonly nint _hwnd;
    private readonly OverlappedPresenter _presenter;
    private readonly WindowSubclass _subclass;
    private readonly DesktopPluginMenuRenderer _renderer;
    private readonly Action<bool> _onRedockRequested;
    private readonly Func<bool> _onToggleBoxes;
    private readonly Func<bool> _onTogglePose;
    private readonly Func<(bool Boxes, bool Pose)> _readOverlays;
    private readonly Action<PointInt32, PointInt32> _onDragMoved;
    private readonly Action<PointInt32> _onDragReleased;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dragTimer;
    private (PointInt32 Cursor, PointInt32 Offset, bool Moved)? _drag;
    private int _primaryButton;
    private bool _expanded, _suppressNextClick, _closing, _hasQuickChoice;
    private PlayerMenuSlot _menuSlot;
    private string _quickIconGeometry = "";
    private VisionPlayerMenu? _currentMenu;
    private Flyout? _quickFlyout;
    private readonly Func<string, JsonElement, Task> _applyControl;
    private readonly bool _overGame;

    internal DesktopPluginOverlayWindow(
        Func<string, JsonElement, Task> applyControl,
        Func<bool> onToggleBoxes,
        Func<bool> onTogglePose,
        Func<(bool Boxes, bool Pose)> readOverlays,
        Action<bool> onRedockRequested,
        Action<PointInt32, PointInt32> onDragMoved,
        Action<PointInt32> onDragReleased,
        bool overGame = false)
    {
        _overGame = overGame;
        _onToggleBoxes = onToggleBoxes;
        _onTogglePose = onTogglePose;
        _readOverlays = readOverlays;
        _onRedockRequested = onRedockRequested;
        _onDragMoved = onDragMoved;
        _onDragReleased = onDragReleased;
        _applyControl = applyControl;

        InitializeComponent();
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _presenter = (OverlappedPresenter)AppWindow.Presenter;
        _presenter.SetBorderAndTitleBar(false, false);
        _presenter.IsAlwaysOnTop = true;
        _presenter.IsResizable = _presenter.IsMinimizable = _presenter.IsMaximizable = false;
        _presenter.PreferredMinimumWidth = 1;
        _presenter.PreferredMinimumHeight = 1;
        AppWindow.IsShownInSwitchers = true;

        int corner = 2; // DWMWCP_ROUND
        _ = DwmSetWindowAttribute(_hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref corner, sizeof(int));

        _subclass = HandleMessage;
        SetWindowSubclass(_hwnd, _subclass, SubclassId, 0);

        var ink = (Brush)OverlayRoot.Resources["PlayerInk"];
        var railBrush = (Brush)OverlayRoot.Resources["RailBrush"];
        var optionBrush = (Brush)OverlayRoot.Resources["OptionBrush"];
        var actionBrush = (Brush)OverlayRoot.Resources["PlayerActionBrush"];
        var optionStyle = (Style)OverlayRoot.Resources["OptionButton"];
        _renderer = new(DynamicControlsPanel, MenuStatusText, optionStyle, railBrush, optionBrush, actionBrush, ink,
            applyControl, UpdateWindowSize);

        _renderer.AttachAssistanceShortcut(CollapsedToggle, () => _closing ? null : _currentMenu,
            message =>
            {
                if (_closing) return;
                SetExpanded(true);
                ShowStatus(message);
            }, () => { if (!_closing && !_expanded) Finished?.Invoke(); });
        _renderer.AttachAssistanceShortcut(MovementButton, () => _closing ? null : _currentMenu?.Movement,
            message =>
            {
                if (_closing) return;
                _menuSlot = PlayerMenuSlot.Movement;
                UpdateMenu(_currentMenu);
                SetExpanded(true);
                ShowStatus(message);
            }, () => { if (!_closing && !_expanded) Finished?.Invoke(); });
        _renderer.AttachAssistanceShortcut(ExpandedIconButton, () => _closing ? null : _currentMenu?.ForSlot(_menuSlot),
            message => { if (!_closing) ShowStatus(message); });

        CollapsedToggle.Click += async (_, _) => await OpenSlotAsync(PlayerMenuSlot.Primary);
        CompanionButton.Click += async (_, _) => await OpenSlotAsync(PlayerMenuSlot.Companion);
        MovementButton.Click += async (_, _) => await OpenSlotAsync(PlayerMenuSlot.Movement);
        async Task OpenSlotAsync(PlayerMenuSlot slot)
        {
            if (_suppressNextClick) { _suppressNextClick = false; return; }
            _quickFlyout?.Hide();
            _quickFlyout = null;
            if (_currentMenu?.ForSlot(slot)?.AutopilotCommand is { } command)
            {
                await ApplyLauncherActionAsync(command, JsonSerializer.SerializeToElement(true));
                return;
            }
            _menuSlot = slot;
            UpdateMenu(_currentMenu);
            SetExpanded(true);
        }
        CollapsedQuickButton.Click += async (_, _) =>
        {
            if (_suppressNextClick) { _suppressNextClick = false; return; }
            if (PlayerQuickChoice.Next(_currentMenu) is { } next)
                await ApplyLauncherActionAsync(next.ControlId, JsonSerializer.SerializeToElement(next.OptionId));
        };
        CollapsedQuickDropdown.Click += (_, _) =>
        {
            OpenQuickChoiceDropdown();
        };
        ExpandedIconButton.Click += (_, _) =>
        {
            if (_suppressNextClick) { _suppressNextClick = false; return; }
            SetExpanded(false);
        };
        RedockButton.Click += (_, _) => _onRedockRequested(false);
        OverlayBoxesButton.Click += (_, _) => { _onToggleBoxes(); SyncOverlayButtons(); };
        PoseOverlayButton.Click += (_, _) => { _onTogglePose(); SyncOverlayButtons(); };

        if (overGame)
        {
            // Another app's window has no dock to return to.
            RedockButton.Content = "Hide";
            AutomationProperties.SetName(RedockButton, "Hide overlays on the game window");
            ToolTipService.SetToolTip(RedockButton, "Turn the overlays back on in Capture");
            ToolTipService.SetToolTip(CollapsedToggle, "Click to expand or drag to move");
        }

        AttachDrag(CollapsedToggle);
        AttachDrag(CollapsedQuickButton);
        AttachDrag(CompanionButton);
        AttachDrag(MovementButton);
        AttachDrag(ExpandedIconButton);
        AttachDrag(DragHeader);

        AppWindow.Closing += (_, args) =>
        {
            if (_closing) return;
            args.Cancel = true;
            _onRedockRequested(true);
        };
        MenuBody.SizeChanged += (_, _) => { if (_expanded) UpdateWindowSize(); };
        UpdateWindowSize();
    }

    internal bool IsExpanded => _expanded;
    internal bool IsDragging => _drag is not null;
    internal nint Handle => _hwnd;
    /// <summary>The user finished with the menu, or changed the quick choice without opening it.</summary>
    internal event Action? Finished;

    internal void SetBusy(bool busy) => _renderer.SetBusy(busy);

    internal void ShowStatus(string? message) => _renderer.ShowStatus(message);

    internal void UpdateMenu(VisionPlayerMenu? menu)
    {
        if (_closing) return;
        _currentMenu = menu;
        if (menu?.ForSlot(_menuSlot) is null) _menuSlot = PlayerMenuSlot.Primary;
        MovementButton.Visibility = menu?.Movement is null ? Visibility.Collapsed : Visibility.Visible;
        CompanionButton.Visibility = menu?.Companion is null ? Visibility.Collapsed : Visibility.Visible;
        if (menu is null)
        {
            Title = "Add-on Overlay";
            _quickFlyout?.Hide();
            _quickFlyout = null;
            _hasQuickChoice = false;
            CollapsedQuickDivider.Visibility = Visibility.Collapsed;
            CollapsedQuickButton.Visibility = Visibility.Collapsed;
            CollapsedQuickDropdown.Visibility = Visibility.Collapsed;
            CollapsedToggle.CornerRadius = new CornerRadius(9);
            _renderer.RenderMenu(null);
            SyncOverlayButtons();
            if (!_expanded) UpdateWindowSize();
            return;
        }
        var display = menu.ForSlot(_menuSlot)!;
        Title = $"{display.Title} Overlay";
        MenuTitle.Text = display.Title;
        const string hint = "click to expand, drag to move";
        DesktopPluginMenuRenderer.SetLauncher(CollapsedToggle, menu, OverlayRoot.Resources, 22, hint);
        if (menu.Movement is { } movement)
            DesktopPluginMenuRenderer.SetLauncher(MovementButton, movement, OverlayRoot.Resources, 22, hint);
        if (menu.Companion is { } companion)
            DesktopPluginMenuRenderer.SetLauncher(CompanionButton, companion, OverlayRoot.Resources, 22, hint);
        DesktopPluginMenuRenderer.SetLauncher(ExpandedIconButton, display, OverlayRoot.Resources, 18,
            "click to collapse, drag to move", expanded: true);
        var (quickControl, quickSelected) = PlayerQuickChoice.Resolve(menu);
        bool hasQuick = quickControl is not null && quickSelected is not null;
        _hasQuickChoice = hasQuick;
        string quickGeom = quickSelected?.IconGeometry ?? "";
        if (!string.Equals(_quickIconGeometry, quickGeom, StringComparison.Ordinal))
        {
            _quickIconGeometry = quickGeom;
            CollapsedQuickIconHost.Child = !string.IsNullOrWhiteSpace(quickGeom)
                ? DesktopPluginMenuRenderer.CreateIcon(quickGeom, (Brush)OverlayRoot.Resources["PlayerInk"], 20)
                : null;
        }
        CollapsedToggle.CornerRadius = hasQuick ? new CornerRadius(9, 0, 0, 9) : new CornerRadius(9);
        CollapsedQuickDivider.Visibility = hasQuick ? Visibility.Visible : Visibility.Collapsed;
        CollapsedQuickButton.Visibility = hasQuick ? Visibility.Visible : Visibility.Collapsed;
        CollapsedQuickDropdown.Visibility = hasQuick ? Visibility.Visible : Visibility.Collapsed;
        if (hasQuick)
        {
            AutomationProperties.SetName(CollapsedQuickButton, $"Cycle {quickControl!.Label}: {quickSelected!.Label}");
            ToolTipService.SetToolTip(CollapsedQuickButton, $"{quickControl.Label}: {quickSelected.Label} (click to cycle or drag to move{(_overGame ? "" : "/redock")})");
            AutomationProperties.SetName(CollapsedQuickDropdown, $"Choose {quickControl.Label}");
            ToolTipService.SetToolTip(CollapsedQuickDropdown, $"Choose {quickControl.Label}");
            CollapsedQuickDropdown.IsEnabled = quickControl.Enabled;
            CollapsedQuickButton.IsEnabled = quickControl.Enabled && quickControl.Options!.Count > 1;
        }
        _renderer.RenderMenu(display);
        SyncOverlayButtons();
        if (!_expanded) UpdateWindowSize();
    }

    private async Task ApplyLauncherActionAsync(string id, JsonElement value)
    {
        _renderer.ShowStatus(null);
        try { await _applyControl(id, value); if (!_closing && !_expanded) Finished?.Invoke(); }
        catch (Exception ex)
        {
            if (_closing) return;
            SetExpanded(true);
            _renderer.ShowStatus(ex.Message);
        }
    }

    private void OpenQuickChoiceDropdown()
    {
        if (_closing) return;
        var (control, _) = PlayerQuickChoice.Resolve(_currentMenu);
        if (control?.Options is not { Count: > 0 }) return;
        if (_quickFlyout is { } openFlyout)
        {
            openFlyout.Hide();
            _quickFlyout = null;
            return;
        }
        var ink = (Brush)OverlayRoot.Resources["PlayerInk"];
        var railBrush = (Brush)OverlayRoot.Resources["RailBrush"];
        var optionBrush = (Brush)OverlayRoot.Resources["OptionBrush"];
        var actionBrush = (Brush)OverlayRoot.Resources["PlayerActionBrush"];
        var optionStyle = (Style)OverlayRoot.Resources["OptionButton"];
        var flyout = DesktopPluginMenuRenderer.BuildQuickIconFlyout(
            control,
            optionStyle,
            railBrush,
            optionBrush,
            actionBrush,
            ink,
            ApplyLauncherActionAsync,
            f => _quickFlyout = f,
            msg => _renderer.ShowStatus(msg));
        _quickFlyout = flyout;
        flyout.ShowAt(CollapsedQuickDropdown);
    }

    internal void SyncOverlayButtons()
    {
        if (_closing) return;
        var (boxes, pose) = _readOverlays();
        OverlayBoxesOn.Visibility = boxes ? Visibility.Visible : Visibility.Collapsed;
        OverlayBoxesText.Text = boxes ? "Hide boundary boxes" : "Show boundary boxes";
        AutomationProperties.SetName(OverlayBoxesButton, OverlayBoxesText.Text);
        PoseOverlayCheck.Visibility = pose ? Visibility.Visible : Visibility.Collapsed;
        PoseOverlayLabel.Text = pose ? "Hide pose overlay" : "Show pose overlay";
        AutomationProperties.SetName(PoseOverlayButton, PoseOverlayLabel.Text);
    }

    internal void SetExpanded(bool expanded)
    {
        if (_closing || _expanded == expanded) return;
        _expanded = expanded;
        if (!expanded)
        {
            _renderer.CollapseDropdowns();
            if (_menuSlot != PlayerMenuSlot.Primary) { _menuSlot = PlayerMenuSlot.Primary; UpdateMenu(_currentMenu); }
        }
        CollapsedPill.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        ExpandedCard.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        SyncOverlayButtons();
        UpdateWindowSize();
        if (!expanded) Finished?.Invoke();
    }

    internal void PresentAt(int x, int y)
    {
        if (_closing) return;
        UpdateWindowSize();
        AppWindow.Move(new PointInt32(x, y));
        DesktopEnvironment.Present(this);
    }

    internal void ContinueExternalDrag(PointInt32 cursor)
    {
        if (_closing) return;
        _primaryButton = GetSystemMetrics(23 /* SM_SWAPBUTTON */) == 0 ? 1 : 2;
        if (GetAsyncKeyState(_primaryButton) >= 0) return;
        var origin = AppWindow.Position;
        _drag = (cursor, new PointInt32(cursor.X - origin.X, cursor.Y - origin.Y), true);
        _suppressNextClick = true;
        EnsureDragTimer();
        _dragTimer!.Start();
    }

    internal void Destroy()
    {
        if (_closing) return;
        _closing = true;
        _dragTimer?.Stop();
        RemoveWindowSubclass(_hwnd, _subclass, SubclassId);
        if (AppWindow.IsVisible) AppWindow.Hide();
        Close();
    }

    private void AttachDrag(UIElement element)
    {
        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!_closing && e.GetCurrentPoint(element).Properties.IsLeftButtonPressed)
                BeginDrag();
        }), true);
    }

    private void BeginDrag()
    {
        if (_closing || _drag is not null || !GetCursorPos(out var cursor)) return;
        _primaryButton = GetSystemMetrics(23 /* SM_SWAPBUTTON */) == 0 ? 1 : 2;
        if (GetAsyncKeyState(_primaryButton) >= 0) return;
        var origin = AppWindow.Position;
        _drag = (cursor, new PointInt32(cursor.X - origin.X, cursor.Y - origin.Y), false);
        EnsureDragTimer();
        _dragTimer!.Start();
    }

    private void EnsureDragTimer()
    {
        if (_dragTimer is not null) return;
        _dragTimer = DispatcherQueue.CreateTimer();
        _dragTimer.Interval = TimeSpan.FromMilliseconds(16);
        _dragTimer.Tick += (_, _) => StepDrag();
    }

    private void StepDrag()
    {
        if (_closing || _drag is not { } state || !GetCursorPos(out var cursor))
        {
            CancelDrag();
            return;
        }
        if (GetAsyncKeyState(_primaryButton) >= 0)
        {
            bool moved = state.Moved;
            CancelDrag();
            if (moved) _onDragReleased(cursor);
            return;
        }
        uint dpi = Math.Max(96u, GetDpiForWindow(_hwnd));
        double scale = dpi / 96d;
        if (!state.Moved)
        {
            if (Math.Max(Math.Abs(cursor.X - state.Cursor.X), Math.Abs(cursor.Y - state.Cursor.Y)) < 5 * scale)
                return;
            state.Moved = true;
            _drag = state;
            _suppressNextClick = true;
            _quickFlyout?.Hide();
            _quickFlyout = null;
            CollapsedToggle.ReleasePointerCaptures();
            CollapsedQuickButton.ReleasePointerCaptures();
            CompanionButton.ReleasePointerCaptures();
            MovementButton.ReleasePointerCaptures();
            ExpandedIconButton.ReleasePointerCaptures();
        }
        int x = cursor.X - state.Offset.X, y = cursor.Y - state.Offset.Y;
        var origin = AppWindow.Position;
        if (origin.X != x || origin.Y != y)
            SetWindowPos(_hwnd, 0, x, y, 0, 0, 0x15 /* NOSIZE | NOZORDER | NOACTIVATE */);
        _onDragMoved(cursor, new PointInt32(x, y));
    }

    private void CancelDrag()
    {
        _dragTimer?.Stop();
        _drag = null;
    }

    private void UpdateWindowSize()
    {
        if (_closing) return;
        uint dpi = Math.Max(96u, GetDpiForWindow(_hwnd));
        double scale = dpi / 96d;
        if (!_expanded)
        {
            int pw = Math.Max(36, (int)Math.Ceiling(((_hasQuickChoice ? 123d : 48d) + (_currentMenu?.ExtraLauncherWidth ?? 0)) * scale));
            int ph = Math.Max(36, (int)Math.Ceiling(48d * scale));
            AppWindow.Resize(new SizeInt32(pw, ph));
            return;
        }
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        double maxDipHeight = Math.Max(220, (area.Height - 24) / scale);
        ControlsScroller.MaxHeight = Math.Max(140, maxDipHeight - 72);
        ExpandedCard.Measure(new Size(328, maxDipHeight));
        double desiredHeight = Math.Clamp(ExpandedCard.DesiredSize.Height, 140, maxDipHeight);
        AppWindow.Resize(new SizeInt32(
            Math.Max(200, (int)Math.Ceiling(328 * scale)),
            Math.Max(140, (int)Math.Ceiling(desiredHeight * scale))));
    }

    private nint HandleMessage(nint hwnd, uint msg, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (msg == 0x0024 /* WM_GETMINMAXINFO */ && lParam != 0)
        {
            var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            info.ptMinTrackSize = new POINT { x = 1, y = 1 };
            Marshal.StructureToPtr(info, lParam, false);
            return 0;
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowSubclass(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, WindowSubclass callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, WindowSubclass callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointInt32 cursor);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
