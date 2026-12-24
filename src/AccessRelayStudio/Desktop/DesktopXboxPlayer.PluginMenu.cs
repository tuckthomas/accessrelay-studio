using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace AccessRelayStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    private DesktopPluginMenuRenderer? _pluginMenuRenderer;
    private DesktopPluginOverlayWindow? _floatingPlugin;
    private VisionPlayerMenu? _currentPluginMenu;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _pluginDragTimer;
    private (PointInt32 Cursor, bool Moved)? _pluginDrag;
    private Button? _pluginDragSource;
    private Flyout? _quickFlyout;
    private IReadOnlyList<Button>? _quickFlyoutButtons;
    private int _pluginDragButton;
    private bool _pluginUndocked, _suppressPluginClick, _suppressQuickClick, _dockPreviewActive;
    private string _pluginIconGeometry = "";
    private string _pluginQuickIconGeometry = "";

    private void InitializePluginMenu()
    {
        var ink = (Brush)PlayerRoot.Resources["PlayerInk"];
        var railBrush = (Brush)PlayerRoot.Resources["RailBrush"];
        var optionBrush = (Brush)PlayerRoot.Resources["OptionBrush"];
        var actionBrush = (Brush)PlayerRoot.Resources["PlayerActionBrush"];
        var optionStyle = (Style)PlayerRoot.Resources["OptionButton"];
        _pluginMenuRenderer = new(
            PluginControlsPanel,
            PluginMenuStatus,
            optionStyle,
            railBrush,
            optionBrush,
            actionBrush,
            ink,
            ApplyPluginControlFromMenuAsync,
            () => { if (_panel == Panel.PluginMenu) LayoutPlayer(); QueueClip(); });

        PluginButton.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!_closing && e.GetCurrentPoint(PluginButton).Properties.IsLeftButtonPressed)
                BeginPluginButtonDrag(PluginButton);
        }), true);
        PluginQuickButton.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!_closing && e.GetCurrentPoint(PluginQuickButton).Properties.IsLeftButtonPressed)
                BeginPluginButtonDrag(PluginQuickButton);
        }), true);
        PluginMenuBody.SizeChanged += (_, _) => { if (_panel == Panel.PluginMenu) QueueClip(); };
    }

    private Button[] PluginMenuFocusTargets() =>
        _pluginMenuRenderer is { } r ? [.. r.FocusTargets] : [];

    internal static (VisionPlayerControl? Control, VisionPlayerControlOption? Selected) ResolveQuickChoice(VisionPlayerMenu? menu)
    {
        if (menu is null || string.IsNullOrWhiteSpace(menu.QuickChoiceControlId)) return (null, null);
        var control = menu.Controls.FirstOrDefault(c => c.Id == menu.QuickChoiceControlId);
        if (control?.Options is not { Count: > 0 } options) return (control, null);
        var selected = options.FirstOrDefault(o => o.Id == control.SelectedOptionId) ?? options[0];
        return (control, selected);
    }

    private void OpenQuickChoiceDropdown()
    {
        if (_closing) return;
        var (control, _) = ResolveQuickChoice(_currentPluginMenu);
        if (control?.Options is not { Count: > 0 }) return;
        if (_quickFlyout is { } openFlyout)
        {
            openFlyout.Hide();
            _quickFlyout = null;
            return;
        }
        var ink = (Brush)PlayerRoot.Resources["PlayerInk"];
        var railBrush = (Brush)PlayerRoot.Resources["RailBrush"];
        var optionBrush = (Brush)PlayerRoot.Resources["OptionBrush"];
        var actionBrush = (Brush)PlayerRoot.Resources["PlayerActionBrush"];
        var optionStyle = (Style)PlayerRoot.Resources["OptionButton"];
        var flyout = DesktopPluginMenuRenderer.BuildQuickIconFlyout(
            control,
            optionStyle,
            railBrush,
            optionBrush,
            actionBrush,
            ink,
            ApplyPluginControlFromMenuAsync,
            f => _quickFlyout = f,
            ShowNotice,
            buttons => _quickFlyoutButtons = buttons);
        _quickFlyout = flyout;
        flyout.ShowAt(PluginQuickButton);
    }

    private void RefreshPluginMenuState(bool forceRender = false)
    {
        var menu = ReadPluginMenu?.Invoke();
        bool changed = forceRender || !MenusEqual(_currentPluginMenu, menu);
        _currentPluginMenu = menu;
        if (menu is null)
        {
            _quickFlyout?.Hide();
            _quickFlyout = null;
            PluginDockUnit.Visibility = Visibility.Collapsed;
            PluginQuickDivider.Visibility = Visibility.Collapsed;
            PluginQuickButton.Visibility = Visibility.Collapsed;
            PluginDockQuickGhostIcon.Visibility = Visibility.Collapsed;
            PluginDockTarget.Visibility = Visibility.Collapsed;
            if (_panel == Panel.PluginMenu) ShowPanel(Panel.Grip);
            if (_floatingPlugin is not null)
            {
                _floatingPlugin.Destroy();
                _floatingPlugin = null;
                _pluginUndocked = false;
            }
            SetDockPreview(false);
            return;
        }

        if (!string.Equals(_pluginIconGeometry, menu.IconGeometry, StringComparison.Ordinal))
        {
            _pluginIconGeometry = menu.IconGeometry;
            var ink = (Brush)PlayerRoot.Resources["PlayerInk"];
            PluginIconHost.Child = DesktopPluginMenuRenderer.CreateIcon(menu.IconGeometry, ink, 20);
            PluginDockGhostIcon.Child = DesktopPluginMenuRenderer.CreateIcon(menu.IconGeometry, ink, 18);
        }

        var (quickControl, quickSelected) = ResolveQuickChoice(menu);
        bool hasQuick = quickControl is not null && quickSelected is not null;
        string quickGeom = quickSelected?.IconGeometry ?? "";
        if (!string.Equals(_pluginQuickIconGeometry, quickGeom, StringComparison.Ordinal))
        {
            _pluginQuickIconGeometry = quickGeom;
            if (!string.IsNullOrWhiteSpace(quickGeom))
            {
                var ink = (Brush)PlayerRoot.Resources["PlayerInk"];
                PluginQuickIconHost.Child = DesktopPluginMenuRenderer.CreateIcon(quickGeom, ink, 20);
                PluginDockQuickGhostIcon.Child = DesktopPluginMenuRenderer.CreateIcon(quickGeom, ink, 18);
            }
            else
            {
                PluginQuickIconHost.Child = null;
                PluginDockQuickGhostIcon.Child = null;
            }
        }

        PluginMenuTitle.Text = menu.Title;
        AutomationProperties.SetName(PluginButton, $"{menu.Title} controls");
        ToolTipService.SetToolTip(PluginButton, $"{menu.Title} controls (click to toggle, drag to undock)");
        PluginButton.CornerRadius = hasQuick ? new CornerRadius(7, 0, 0, 7) : new CornerRadius(7);
        PluginQuickDivider.Visibility = VisibilityFor(hasQuick);
        PluginQuickButton.Visibility = VisibilityFor(hasQuick);
        PluginDockQuickGhostIcon.Visibility = VisibilityFor(hasQuick);
        if (hasQuick)
        {
            AutomationProperties.SetName(PluginQuickButton, $"{quickControl!.Label}: {quickSelected!.Label}");
            ToolTipService.SetToolTip(PluginQuickButton, $"{quickControl.Label}: {quickSelected.Label} (click to switch, drag to undock)");
            PluginQuickButton.IsEnabled = quickControl.Enabled;
        }
        PluginDockUnit.Visibility = VisibilityFor(!_pluginUndocked);

        if (!changed) return;
        if (_pluginUndocked && _floatingPlugin is not null)
            _floatingPlugin.UpdateMenu(menu);
        else if (_panel == Panel.PluginMenu)
            _pluginMenuRenderer?.RenderMenu(menu);
    }

    internal static bool MenusEqual(VisionPlayerMenu? a, VisionPlayerMenu? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.Title != b.Title || a.IconGeometry != b.IconGeometry || a.QuickChoiceControlId != b.QuickChoiceControlId || a.Controls.Count != b.Controls.Count) return false;
        for (int i = 0; i < a.Controls.Count; i++)
        {
            var ca = a.Controls[i];
            var cb = b.Controls[i];
            if (ca.Id != cb.Id || ca.Label != cb.Label || ca.Kind != cb.Kind || ca.Enabled != cb.Enabled ||
                ca.BoolValue != cb.BoolValue || ca.IntValue != cb.IntValue || ca.MinValue != cb.MinValue ||
                ca.MaxValue != cb.MaxValue || ca.SelectedOptionId != cb.SelectedOptionId) return false;
            int optCountA = ca.Options?.Count ?? 0;
            int optCountB = cb.Options?.Count ?? 0;
            if (optCountA != optCountB) return false;
            for (int j = 0; j < optCountA; j++)
            {
                if (ca.Options![j] != cb.Options![j]) return false;
            }
        }
        return true;
    }

    private async Task ApplyPluginControlFromMenuAsync(string controlId, JsonElement value)
    {
        if (ApplyPluginControl is not { } apply) return;
        _pluginMenuRenderer?.SetBusy(true);
        _floatingPlugin?.SetBusy(true);
        if (_panel == Panel.PluginMenu) _pluginMenuRenderer?.RenderMenu(_currentPluginMenu);
        if (_pluginUndocked) _floatingPlugin?.UpdateMenu(_currentPluginMenu);

        try
        {
            var updated = await apply(controlId, value);
            if (_closing) return;
            if (updated is not null) _currentPluginMenu = updated;
        }
        finally
        {
            _pluginMenuRenderer?.SetBusy(false);
            _floatingPlugin?.SetBusy(false);
            if (!_closing)
            {
                RefreshPluginMenuState(forceRender: true);
                RefreshPlayerState();
                LayoutPlayer();
            }
        }
    }

    private void BeginPluginButtonDrag(Button source)
    {
        if (_closing || _pluginUndocked || _pluginDrag is not null || !GetCursorPos(out var cursor)) return;
        _pluginDragButton = GetSystemMetrics(23 /* SM_SWAPBUTTON */) == 0 ? 1 : 2;
        if (GetAsyncKeyState(_pluginDragButton) >= 0) return;
        _pluginDragSource = source;
        _pluginDrag = (cursor, false);
        if (_pluginDragTimer is null)
        {
            _pluginDragTimer = DispatcherQueue.CreateTimer();
            _pluginDragTimer.Interval = TimeSpan.FromMilliseconds(16);
            _pluginDragTimer.Tick += (_, _) => StepPluginButtonDrag();
        }
        _pluginDragTimer.Start();
    }

    private void StepPluginButtonDrag()
    {
        if (_closing || _pluginDrag is not { } state || !GetCursorPos(out var cursor))
        {
            CancelPluginDrag();
            return;
        }
        if (GetAsyncKeyState(_pluginDragButton) >= 0)
        {
            CancelPluginDrag();
            return;
        }
        double scale = PlayerRoot.XamlRoot?.RasterizationScale ?? 1d;
        if (Math.Max(Math.Abs(cursor.X - state.Cursor.X), Math.Abs(cursor.Y - state.Cursor.Y)) < 6 * scale)
            return;

        var source = _pluginDragSource;
        CancelPluginDrag();
        if (source == PluginQuickButton) _suppressQuickClick = true;
        else _suppressPluginClick = true;
        source?.ReleasePointerCaptures();
        _quickFlyout?.Hide();
        _quickFlyout = null;
        DetachPluginToFloating(cursor);
    }

    private void CancelPluginDrag()
    {
        _pluginDragTimer?.Stop();
        _pluginDrag = null;
        _pluginDragSource = null;
    }

    private void DetachPluginToFloating(PointInt32 cursor)
    {
        if (_closing || _currentPluginMenu is null) return;
        _pluginUndocked = true;
        PluginDockUnit.Visibility = Visibility.Collapsed;
        if (_panel == Panel.PluginMenu) ShowPanel(Panel.Grip);
        else LayoutPlayer();

        var floating = _floatingPlugin ??= new DesktopPluginOverlayWindow(
            ApplyPluginControlFromMenuAsync,
            () => { ToggleDetectionBoxes(); return _showRegions; },
            () =>
            {
                if (_showPose)
                {
                    TogglePoseOverlay(false);
                    return false;
                }
                var status = ReadPoseStatus?.Invoke() ?? new(false, false, "Pose detection is unavailable until capture starts.");
                if (!status.Supported)
                {
                    _floatingPlugin?.ShowStatus(status.Reason);
                    ShowNotice(status.Reason);
                    return false;
                }
                if (!status.EnabledInPlugin)
                {
                    _returnPanelFromModal = Panel.Grip;
                    ShowPanel(Panel.PosePrompt, false, PoseModalEnable);
                    return false;
                }
                ActivatePoseOverlay();
                return true;
            },
            () => (_showRegions, _showPose),
            expandRequested => RedockPlugin(expandRequested),
            HandleFloatingOverlayDragged,
            HandleFloatingOverlayReleased);

        floating.UpdateMenu(_currentPluginMenu);
        double scale = PlayerRoot.XamlRoot?.RasterizationScale ?? 1d;
        var (quickControl, quickSelected) = ResolveQuickChoice(_currentPluginMenu);
        bool hasQuick = quickControl is not null && quickSelected is not null;
        int halfWidth = (int)Math.Round((hasQuick ? 46 : 24) * scale);
        int halfHeight = (int)Math.Round(24 * scale);
        floating.PresentAt(cursor.X - halfWidth, cursor.Y - halfHeight);
        floating.ContinueExternalDrag(cursor);
        SetDockPreview(IsNearPluginDock(cursor));
    }

    private void HandleFloatingOverlayDragged(PointInt32 cursor, PointInt32 _)
        => SetDockPreview(IsNearPluginDock(cursor));

    private void HandleFloatingOverlayReleased(PointInt32 cursor)
    {
        bool near = IsNearPluginDock(cursor);
        SetDockPreview(false);
        if (near) RedockPlugin(openMenu: false);
    }

    private void RedockPlugin(bool openMenu)
    {
        SetDockPreview(false);
        _pluginUndocked = false;
        if (_floatingPlugin is { } floating)
        {
            _floatingPlugin = null;
            floating.Destroy();
        }
        RefreshPluginMenuState();
        if (openMenu && _currentPluginMenu is not null) ShowPanel(Panel.PluginMenu);
        else LayoutPlayer();
    }

    private bool IsNearPluginDock(PointInt32 cursor)
    {
        if (_closing || !AppWindow.IsVisible || PlayerRoot.XamlRoot is not { } root ||
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            return false;

        double scale = root.RasterizationScale;
        Point railOrigin = Rail.TransformToVisual(PlayerRoot).TransformPoint(default);
        var topLeft = new PointInt32((int)Math.Floor(railOrigin.X * scale), (int)Math.Floor(railOrigin.Y * scale));
        if (!ClientToScreen(_frame, ref topLeft)) return false;

        int width = Math.Max((int)Math.Ceiling(Math.Max(Rail.ActualWidth, 128) * scale), (int)Math.Round(128 * scale));
        int height = Math.Max((int)Math.Ceiling(Math.Max(Rail.ActualHeight, 48) * scale), (int)Math.Round(48 * scale));
        int margin = (int)Math.Round(56 * scale);

        return cursor.X >= topLeft.X - margin && cursor.X <= topLeft.X + width + margin &&
               cursor.Y >= topLeft.Y - margin && cursor.Y <= topLeft.Y + height + margin;
    }

    private void SetDockPreview(bool active)
    {
        if (_dockPreviewActive == active) return;
        _dockPreviewActive = active;
        Rail.Opacity = active ? 0.56 : 1.0;
        PluginDockTarget.Visibility = VisibilityFor(active && _pluginUndocked && _currentPluginMenu is not null);
        QueueClip();
    }

    private void SyncOverlayControlsState() => _floatingPlugin?.SyncOverlayButtons();

    private void DisposePluginMenu()
    {
        CancelPluginDrag();
        CloseQuickChoiceDropdown();
        _pluginMenuRenderer?.CollapseDropdowns();
        _pluginUndocked = false;
        SetDockPreview(false);
        if (_floatingPlugin is { } floating)
        {
            _floatingPlugin = null;
            floating.Destroy();
        }
    }

    private void CloseQuickChoiceDropdown()
    {
        _quickFlyout?.Hide();
        _quickFlyout = null;
        _quickFlyoutButtons = null;
    }

    private (PointInt32 Original, PointInt32 Target)? _guideCursor;
    private int _guideHoverRequest;

    private void RestoreGuideCursor()
    {
        _guideHoverRequest++;
        var saved = _guideCursor;
        _guideCursor = null;
        if (saved is { } cursor && GetCursorPos(out var current)
            && current.X == cursor.Target.X && current.Y == cursor.Target.Y)
            SetCursorPos(cursor.Original.X, cursor.Original.Y);
    }

    private void HoverElementCenter(FrameworkElement element)
    {
        int request = ++_guideHoverRequest;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (request != _guideHoverRequest || _panel != Panel.Rail || Selected() != Guide ||
                _closing || !_focused || PlayerRoot.XamlRoot is not { } root ||
                element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
                return;
            double scale = root.RasterizationScale;
            Point center = element.TransformToVisual(PlayerRoot).TransformPoint(
                new Point(element.ActualWidth * 0.5, element.ActualHeight * 0.5));
            var screen = new PointInt32((int)Math.Round(center.X * scale), (int)Math.Round(center.Y * scale));
            if (ClientToScreen(_frame, ref screen) && GetCursorPos(out var original) && SetCursorPos(screen.X, screen.Y))
                _guideCursor = (original, screen);
        });
    }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hwnd, ref PointInt32 point);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);
}
