using System.IO;
using System.Security;
using System.Text.Json;
using AccessRelayStudio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using ShapesPath = Microsoft.UI.Xaml.Shapes.Path;

namespace AccessRelayStudio.Desktop;

internal sealed class DesktopPluginMenuRenderer
{
    private readonly StackPanel _panel;
    private readonly TextBlock _statusText;
    private readonly Style _optionButtonStyle;
    private readonly Brush _railBrush;
    private readonly Brush _optionBrush;
    private readonly Brush _actionBrush;
    private readonly Brush _inkBrush;
    private readonly Func<string, JsonElement, Task> _applyControl;
    private readonly Action? _onLayoutChanged;
    private Flyout? _activeFlyout;
    private Button? _activeFlyoutTrigger;
    private IReadOnlyList<Button>? _activeFlyoutButtons;
    private bool _busy;

    internal List<Button> FocusTargets { get; } = [];
    internal Button? ActiveFlyoutTrigger => _activeFlyoutTrigger;
    internal IReadOnlyList<Button>? ActiveFlyoutButtons => _activeFlyoutButtons;

    internal DesktopPluginMenuRenderer(
        StackPanel panel,
        TextBlock statusText,
        Style optionButtonStyle,
        Brush railBrush,
        Brush optionBrush,
        Brush actionBrush,
        Brush inkBrush,
        Func<string, JsonElement, Task> applyControl,
        Action? onLayoutChanged = null)
    {
        _panel = panel;
        _statusText = statusText;
        _optionButtonStyle = optionButtonStyle;
        _railBrush = railBrush;
        _optionBrush = optionBrush;
        _actionBrush = actionBrush;
        _inkBrush = inkBrush;
        _applyControl = applyControl;
        _onLayoutChanged = onLayoutChanged;
    }

    internal void SetBusy(bool busy) => _busy = busy;

    internal void CollapseDropdowns()
    {
        _activeFlyout?.Hide();
        _activeFlyout = null;
        _activeFlyoutTrigger = null;
        _activeFlyoutButtons = null;
    }

    internal void ShowStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            _statusText.Text = "";
            _statusText.Visibility = Visibility.Collapsed;
        }
        else
        {
            _statusText.Text = message;
            _statusText.Visibility = Visibility.Visible;
        }
        _onLayoutChanged?.Invoke();
    }

    private const string PngPrefix = "data:image/png;base64,";

    internal void AttachAssistanceShortcut(Button launcher, Func<VisionPlayerMenu?> read, Action<string> error, Action? finished = null)
    {
        launcher.RightTapped += async (_, e) =>
        {
            var menu = read();
            if (menu?.Assistance is not { } toggle) return;
            e.Handled = true;
            if (_busy || menu.AssistanceTarget is not bool target) return;
            ShowStatus(null);
            try
            {
                await _applyControl(toggle.Id, JsonSerializer.SerializeToElement(target));
                finished?.Invoke();
            }
            catch (Exception ex) { error(ex.Message); }
        };
    }

    internal static void SetLauncher(Button button, VisionPlayerMenu menu, ResourceDictionary resources, double size, string hint, bool expanded = false)
    {
        bool? indicator = menu.Indicator;
        string state = indicator switch { true => ", on", false => ", off", null => "" };
        if (menu.Assistance is { } assistance)
        {
            state = $", {assistance.Label}{state}";
            if (assistance.Enabled) hint += menu.MovementId is null ? ", right-click to toggle assistance" : ", right-click to toggle movement";
        }
        string label = (expanded ? "Collapse " + menu.Title + " overlay" : menu.Title + " controls") + state;
        if (!expanded && menu.AutopilotCommand != null)
        {
            label = menu.Controls[0].Label + state;
            hint = "click to toggle, drag to move";
        }
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, $"{label} ({hint})");
        var icon = CreateIcon(menu.IconGeometry, (Brush)resources["PlayerInk"], size);
        if (indicator is not bool lit) { button.Content = icon; return; }

        var grid = new Grid { Width = 36, Height = 32, IsHitTestVisible = false };
        icon.Margin = new Thickness(7, 0, 0, 0);
        grid.Children.Add(icon);
        var led = new Border
        {
            Width = 7, Height = 7, CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
            Background = (Brush)resources[lit ? "SubjectOutline" : "PlayerInk"],
            Opacity = lit ? 1 : 0.28
        };
        if (lit)
            grid.Children.Add(new Border
            {
                Width = 13, Height = 13, CornerRadius = new CornerRadius(7), Margin = new Thickness(-3, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
                Background = led.Background, Opacity = 0.24
            });
        grid.Children.Add(led);
        button.Content = grid;
    }

    internal static FrameworkElement CreateIcon(string geometryData, Brush stroke, double size = 24)
    {
        if (string.IsNullOrWhiteSpace(geometryData))
        {
            return new FontIcon { Glyph = "\uE713", FontSize = 16, Foreground = stroke };
        }
        try
        {
            if (geometryData.StartsWith(PngPrefix, StringComparison.Ordinal))
            {
                if (geometryData.Length > 128 * 1024) throw new FormatException("Oversized add-on icon.");
                using var bytes = new MemoryStream(Convert.FromBase64String(geometryData[PngPrefix.Length..]));
                using var stream = bytes.AsRandomAccessStream();
                var bitmap = new BitmapImage { DecodePixelWidth = 128 };
                bitmap.SetSource(stream);
                double height = size * bitmap.PixelHeight / Math.Max(1, bitmap.PixelWidth);
                return new Border
                {
                    Width = size,
                    Height = Math.Min(size, height),
                    CornerRadius = new CornerRadius(size / 6),
                    Background = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.Uniform },
                    IsHitTestVisible = false
                };
            }
            string escaped = SecurityElement.Escape(geometryData) ?? "";
            string xaml =
                $"<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
                $"Width='{size}' Height='{size}' Stretch='Uniform' " +
                $"StrokeThickness='1.75' StrokeStartLineCap='Round' StrokeEndLineCap='Round' StrokeLineJoin='Round' " +
                $"Data='{escaped}'/>";
            if (XamlReader.Load(xaml) is ShapesPath path)
            {
                path.Stroke = stroke;
                return path;
            }
        }
        catch
        {
            // Fall back to a standard glyph if a plugin supplies malformed icon data.
        }
        return new FontIcon { Glyph = "\uE713", FontSize = 16, Foreground = stroke };
    }

    internal void Render(VisionPlayerMenu? menu)
    {
        CollapseDropdowns();
        _panel.Children.Clear();
        FocusTargets.Clear();
        if (menu is null || menu.Controls.Count == 0)
        {
            _onLayoutChanged?.Invoke();
            return;
        }

        foreach (var control in menu.Controls)
        {
            switch (control.Kind)
            {
                case VisionPlayerControlKind.Choice:
                    _panel.Children.Add(BuildChoice(control));
                    break;
                case VisionPlayerControlKind.Toggle:
                    _panel.Children.Add(BuildToggle(control));
                    break;
                case VisionPlayerControlKind.Stepper:
                    _panel.Children.Add(BuildStepper(control));
                    break;
                case VisionPlayerControlKind.Action:
                    _panel.Children.Add(BuildAction(control));
                    break;
            }
        }
        _onLayoutChanged?.Invoke();
    }

    private UIElement BuildChoice(VisionPlayerControl control)
    {
        var container = new StackPanel { Spacing = 4 };
        container.Children.Add(new TextBlock
        {
            Text = control.Label,
            FontSize = 13,
            Foreground = _inkBrush,
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap
        });

        var options = control.Options ?? [];
        var selectedOption = options.FirstOrDefault(o => o.Id == control.SelectedOptionId);
        var selected = selectedOption?.Label ?? "Select…";

        var triggerContent = new Grid { ColumnSpacing = 8 };
        bool hasSelectedIcon = !string.IsNullOrWhiteSpace(selectedOption?.IconGeometry);
        if (hasSelectedIcon)
            triggerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        triggerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        triggerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (hasSelectedIcon)
        {
            var triggerIcon = CreateIcon(selectedOption!.IconGeometry!, _inkBrush, 16);
            triggerIcon.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(triggerIcon, 0);
            triggerContent.Children.Add(triggerIcon);
        }
        var labelText = new TextBlock
        {
            Text = selected,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(labelText, hasSelectedIcon ? 1 : 0);
        var chevron = new ShapesPath
        {
            Width = 14,
            Height = 14,
            Stretch = Stretch.None,
            VerticalAlignment = VerticalAlignment.Center,
            Stroke = _inkBrush,
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Data = GeometryFromData("M2,5 L7,10 L12,5")
        };
        Grid.SetColumn(chevron, hasSelectedIcon ? 2 : 1);
        triggerContent.Children.Add(labelText);
        triggerContent.Children.Add(chevron);

        var trigger = new PlayerOverlayButton
        {
            Style = _optionButtonStyle,
            Height = 38,
            Padding = new Thickness(12, 0, 12, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsEnabled = control.Enabled && !_busy && options.Count > 0,
            Content = triggerContent
        };
        AutomationProperties.SetName(trigger, $"{control.Label}, {selected}");

        if (options.Count > 0)
        {
            var list = new StackPanel { Spacing = 4 };
            Button? initialFocus = null;
            var flyout = new Flyout
            {
                Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
                ShouldConstrainToRootBounds = false,
                FlyoutPresenterStyle = BuildPopoverStyle(),
                Content = new ScrollViewer
                {
                    MaxHeight = 280,
                    HorizontalScrollMode = ScrollMode.Disabled,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = list
                }
            };

            foreach (var option in options)
            {
                bool active = option.Id == control.SelectedOptionId;
                UIElement itemContent;
                if (!string.IsNullOrWhiteSpace(option.IconGeometry))
                {
                    var row = new Grid { ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var optionIcon = CreateIcon(option.IconGeometry, _inkBrush, 16);
                    optionIcon.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(optionIcon, 0);
                    var optionText = new TextBlock
                    {
                        Text = option.Label,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(optionText, 1);
                    row.Children.Add(optionIcon);
                    row.Children.Add(optionText);
                    itemContent = row;
                }
                else
                {
                    itemContent = new TextBlock
                    {
                        Text = option.Label,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                }
                var item = new PlayerOverlayButton
                {
                    Style = _optionButtonStyle,
                    Height = 36,
                    Padding = new Thickness(10, 0, 10, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = active ? _actionBrush : _optionBrush,
                    Content = itemContent,
                    IsEnabled = control.Enabled && !_busy
                };
                AutomationProperties.SetName(item, $"{option.Label}" + (active ? ", selected" : ""));
                item.Click += async (_, _) =>
                {
                    flyout.Hide();
                    await RunControlAsync(control.Id, JsonSerializer.SerializeToElement(option.Id));
                };
                list.Children.Add(item);
                initialFocus ??= active ? item : null;
                if (active) initialFocus = item;
            }
            initialFocus ??= list.Children.OfType<Button>().FirstOrDefault();

            flyout.Opening += (_, _) =>
                list.Width = Math.Max(220, trigger.ActualWidth - 10);
            flyout.Opened += (_, _) =>
            {
                _activeFlyout = flyout;
                _activeFlyoutTrigger = trigger;
                _activeFlyoutButtons = [.. list.Children.OfType<Button>()];
                chevron.Data = GeometryFromData("M2,10 L7,5 L12,10");
                initialFocus?.Focus(FocusState.Programmatic);
            };
            flyout.Closed += (_, _) =>
            {
                chevron.Data = GeometryFromData("M2,5 L7,10 L12,5");
                if (ReferenceEquals(_activeFlyout, flyout))
                {
                    _activeFlyout = null;
                    _activeFlyoutTrigger = null;
                    _activeFlyoutButtons = null;
                }
            };
            trigger.Click += (_, _) =>
            {
                if (ReferenceEquals(_activeFlyout, flyout)) flyout.Hide();
                else flyout.ShowAt(trigger);
            };
        }

        container.Children.Add(trigger);
        FocusTargets.Add(trigger);
        return container;
    }

    internal static Flyout BuildQuickIconFlyout(
        VisionPlayerControl control,
        Style optionButtonStyle,
        Brush railBrush,
        Brush optionBrush,
        Brush actionBrush,
        Brush inkBrush,
        Func<string, JsonElement, Task> applyControl,
        Action<Flyout?>? onFlyoutChanged = null,
        Action<string>? onError = null,
        Action<IReadOnlyList<Button>?>? onButtonsChanged = null)
    {
        var options = control.Options ?? [];
        // WinUI draws its expanded scrollbar over the right edge of the viewport.
        const double columnWidth = 44;
        const double scrollbarGutter = 20;
        var column = new StackPanel { Spacing = 4, Width = columnWidth, HorizontalAlignment = HorizontalAlignment.Left };
        Button? initialFocus = null;
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            ShouldConstrainToRootBounds = false,
            FlyoutPresenterStyle = BuildQuickPopoverStyle(railBrush, optionBrush),
            Content = new ScrollViewer
            {
                Width = columnWidth + scrollbarGutter,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MaxHeight = 320,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = column
            }
        };

        foreach (var option in options)
        {
            bool active = option.Id == control.SelectedOptionId;
            string data = option.IconGeometry ?? "";
            var icon = CreateIcon(data, inkBrush, data.StartsWith(PngPrefix, StringComparison.Ordinal) ? 34 : 20);
            var item = new PlayerOverlayButton
            {
                Style = optionButtonStyle,
                Width = 40,
                Height = 40,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = active ? actionBrush : optionBrush,
                Content = icon,
                IsEnabled = control.Enabled
            };
            AutomationProperties.SetName(item, $"{option.Label}" + (active ? ", selected" : ""));
            ToolTipService.SetToolTip(item, option.Label);
            item.Click += async (_, _) =>
            {
                flyout.Hide();
                try { await applyControl(control.Id, JsonSerializer.SerializeToElement(option.Id)); }
                catch (Exception ex) { onError?.Invoke(ex.Message); }
            };
            column.Children.Add(item);
            if (active) initialFocus = item;
        }
        initialFocus ??= column.Children.OfType<Button>().FirstOrDefault();
        flyout.Opened += (_, _) =>
        {
            onFlyoutChanged?.Invoke(flyout);
            onButtonsChanged?.Invoke([.. column.Children.OfType<Button>()]);
            initialFocus?.Focus(FocusState.Programmatic);
        };
        flyout.Closed += (_, _) =>
        {
            onFlyoutChanged?.Invoke(null);
            onButtonsChanged?.Invoke(null);
        };
        return flyout;
    }

    private static Style BuildQuickPopoverStyle(Brush railBrush, Brush optionBrush)
    {
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4)));
        style.Setters.Add(new Setter(Control.BackgroundProperty, railBrush));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, optionBrush));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(10)));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 74d));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 74d));
        return style;
    }

    private Style BuildPopoverStyle()
    {
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4)));
        style.Setters.Add(new Setter(Control.BackgroundProperty, _railBrush));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, _optionBrush));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(10)));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 220d));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 360d));
        return style;
    }

    internal void RenderMenu(VisionPlayerMenu? menu) => Render(menu);

    private UIElement BuildToggle(VisionPlayerControl control)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = control.Label,
            FontSize = 14,
            Foreground = _inkBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var toggle = new PlayerOverlayButton
        {
            Style = _optionButtonStyle,
            Width = 62,
            Height = 34,
            Padding = new Thickness(0),
            Background = control.BoolValue ? _actionBrush : _optionBrush,
            Content = control.BoolValue ? "On" : "Off",
            IsEnabled = control.Enabled && !_busy
        };
        Grid.SetColumn(toggle, 1);
        AutomationProperties.SetName(toggle, $"{control.Label}, {(control.BoolValue ? "On" : "Off")}");
        toggle.Click += async (_, _) =>
            await RunControlAsync(control.Id, JsonSerializer.SerializeToElement(!control.BoolValue));

        row.Children.Add(label);
        row.Children.Add(toggle);
        FocusTargets.Add(toggle);
        return row;
    }

    private UIElement BuildAction(VisionPlayerControl control)
    {
        var action = new PlayerOverlayButton
        {
            Style = _optionButtonStyle,
            Height = 38,
            Padding = new Thickness(12, 0, 12, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = control.Label,
            IsEnabled = control.Enabled && !_busy
        };
        AutomationProperties.SetName(action, control.Label);
        action.Click += async (_, _) => await RunControlAsync(control.Id, JsonSerializer.SerializeToElement(true));
        FocusTargets.Add(action);
        return action;
    }

    private UIElement BuildStepper(VisionPlayerControl control)
    {
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock
        {
            Text = control.Label,
            FontSize = 14,
            Foreground = _inkBrush,
            TextWrapping = TextWrapping.Wrap
        });

        var stepperRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        var minus = new PlayerOverlayButton
        {
            Style = _optionButtonStyle,
            Width = 36,
            Height = 36,
            Padding = new Thickness(0),
            Content = "−",
            IsEnabled = control.Enabled && !_busy && control.IntValue > control.MinValue
        };
        AutomationProperties.SetName(minus, $"Decrease {control.Label}");
        minus.Click += async (_, _) =>
            await RunControlAsync(control.Id, JsonSerializer.SerializeToElement(Math.Max(control.MinValue, control.IntValue - 1)));

        var field = new TextBox
        {
            Text = control.IntValue.ToString(),
            IsReadOnly = true,
            IsTabStop = false,
            Width = 56,
            Height = 36,
            FontSize = 14,
            TextAlignment = TextAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } }
        };
        AutomationProperties.SetName(field, control.Label);

        var plus = new PlayerOverlayButton
        {
            Style = _optionButtonStyle,
            Width = 36,
            Height = 36,
            Padding = new Thickness(0),
            Content = "+",
            IsEnabled = control.Enabled && !_busy && control.IntValue < control.MaxValue
        };
        AutomationProperties.SetName(plus, $"Increase {control.Label}");
        plus.Click += async (_, _) =>
            await RunControlAsync(control.Id, JsonSerializer.SerializeToElement(Math.Min(control.MaxValue, control.IntValue + 1)));

        stepperRow.Children.Add(minus);
        stepperRow.Children.Add(field);
        stepperRow.Children.Add(plus);
        FocusTargets.Add(minus);
        FocusTargets.Add(plus);
        stack.Children.Add(stepperRow);
        return stack;
    }

    private async Task RunControlAsync(string controlId, JsonElement value)
    {
        ShowStatus(null);
        try { await _applyControl(controlId, value); }
        catch (Exception ex) { ShowStatus(ex.Message); }
    }

    private static Geometry? GeometryFromData(string pathData)
    {
        try
        {
            string xaml = $"<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Data='{SecurityElement.Escape(pathData)}'/>";
            if (XamlReader.Load(xaml) is ShapesPath path)
            {
                var data = path.Data;
                path.Data = null;
                return data;
            }
        }
        catch { }
        return null;
    }
}
