using System.Runtime.InteropServices;
using System.Text.Json;
using EliteScriptStudio.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace EliteScriptStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    private DesktopPluginMenuRenderer? _pluginMenuRenderer;
    private DesktopPluginOverlayWindow? _floatingPlugin;
    private VisionPlayerMenu? _currentPluginMenu;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _pluginDragTimer;
    private (PointInt32 Cursor, bool Moved)? _pluginDrag;
    private int _pluginDragButton;
    private bool _pluginUndocked, _suppressPluginClick, _dockPreviewActive;
    private string _pluginIconGeometry = "";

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
                BeginPluginButtonDrag();
        }), true);
        PluginMenuBody.SizeChanged += (_, _) => { if (_panel == Panel.PluginMenu) QueueClip(); };
    }

    private Button[] PluginMenuFocusTargets() =>
        _pluginMenuRenderer is { } r ? [.. r.FocusTargets] : [];

    private void RefreshPluginMenuState(bool forceRender = false)
    {
        var menu = ReadPluginMenu?.Invoke();
        bool changed = forceRender || !MenusEqual(_currentPluginMenu, menu);
        _currentPluginMenu = menu;
        if (menu is null)
        {
            PluginButton.Visibility = Visibility.Collapsed;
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

        PluginMenuTitle.Text = menu.Title;
        AutomationProperties.SetName(PluginButton, $"{menu.Title} controls");
        ToolTipService.SetToolTip(PluginButton, $"{menu.Title} controls (click to toggle, drag to undock)");
        PluginButton.Visibility = VisibilityFor(!_pluginUndocked);

        if (!changed) return;
        if (_pluginUndocked && _floatingPlugin is not null)
            _floatingPlugin.UpdateMenu(menu);
        else if (_panel == Panel.PluginMenu)
            _pluginMenuRenderer?.RenderMenu(menu);
    }

    private static bool MenusEqual(VisionPlayerMenu? a, VisionPlayerMenu? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.Title != b.Title || a.IconGeometry != b.IconGeometry || a.Controls.Count != b.Controls.Count) return false;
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

    private void BeginPluginButtonDrag()
    {
        if (_closing || _pluginUndocked || _pluginDrag is not null || !GetCursorPos(out var cursor)) return;
        _pluginDragButton = GetSystemMetrics(23 /* SM_SWAPBUTTON */) == 0 ? 1 : 2;
        if (GetAsyncKeyState(_pluginDragButton) >= 0) return;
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

        CancelPluginDrag();
        _suppressPluginClick = true;
        PluginButton.ReleasePointerCaptures();
        DetachPluginToFloating(cursor);
    }

    private void CancelPluginDrag()
    {
        _pluginDragTimer?.Stop();
        _pluginDrag = null;
    }

    private void DetachPluginToFloating(PointInt32 cursor)
    {
        if (_closing || _currentPluginMenu is null) return;
        _pluginUndocked = true;
        PluginButton.Visibility = Visibility.Collapsed;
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
        int half = (int)Math.Round(24 * scale);
        floating.PresentAt(cursor.X - half, cursor.Y - half);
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

        int width = Math.Max((int)Math.Ceiling(Math.Max(Rail.ActualWidth, 88) * scale), (int)Math.Round(88 * scale));
        int height = Math.Max((int)Math.Ceiling(Math.Max(Rail.ActualHeight, 48) * scale), (int)Math.Round(48 * scale));
        int margin = (int)Math.Round(52 * scale);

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
        SetDockPreview(false);
        if (_floatingPlugin is { } floating)
        {
            _floatingPlugin = null;
            floating.Destroy();
        }
    }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hwnd, ref PointInt32 point);
}
