using System.Security;
using System.Text.Json;
using EliteScriptStudio.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using ShapesPath = Microsoft.UI.Xaml.Shapes.Path;

namespace EliteScriptStudio.Desktop;

internal sealed class DesktopPluginMenuRenderer
{
    private readonly StackPanel _panel;
    private readonly TextBlock _statusText;
    private readonly Style _optionButtonStyle;
    private readonly Brush _optionBrush;
    private readonly Brush _actionBrush;
    private readonly Brush _inkBrush;
    private readonly Func<string, JsonElement, Task> _applyControl;
    private readonly Action? _onLayoutChanged;
    private string? _openDropdownId;
    private bool _busy;

    internal List<Button> FocusTargets { get; } = [];

    internal DesktopPluginMenuRenderer(
        StackPanel panel,
        TextBlock statusText,
        Style optionButtonStyle,
        Brush optionBrush,
        Brush actionBrush,
        Brush inkBrush,
        Func<string, JsonElement, Task> applyControl,
        Action? onLayoutChanged = null)
    {
        _panel = panel;
        _statusText = statusText;
        _optionButtonStyle = optionButtonStyle;
        _optionBrush = optionBrush;
        _actionBrush = actionBrush;
        _inkBrush = inkBrush;
        _applyControl = applyControl;
        _onLayoutChanged = onLayoutChanged;
    }

    internal void SetBusy(bool busy) => _busy = busy;

    internal void CollapseDropdowns() => _openDropdownId = null;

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

    internal static UIElement CreateIcon(string geometryData, Brush stroke, double size = 24)
    {
        if (string.IsNullOrWhiteSpace(geometryData))
        {
            return new FontIcon { Glyph = "\uE713", FontSize = 16, Foreground = stroke };
        }
        try
        {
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
            // Fall back to a standard glyph if a plugin supplies malformed SVG data.
        }
        return new FontIcon { Glyph = "\uE713", FontSize = 16, Foreground = stroke };
    }

    internal void Render(VisionPlayerMenu? menu)
    {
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
        var selected = options.FirstOrDefault(o => o.Id == control.SelectedOptionId)?.Label ?? "Select…";
        bool open = _openDropdownId == control.Id;

        var triggerContent = new Grid { ColumnSpacing = 8 };
        triggerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        triggerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var labelText = new TextBlock
        {
            Text = selected,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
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
            Data = GeometryFromData(open ? "M2,10 L7,5 L12,10" : "M2,5 L7,10 L12,5")
        };
        Grid.SetColumn(chevron, 1);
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
        trigger.Click += (_, _) =>
        {
            _openDropdownId = _openDropdownId == control.Id ? null : control.Id;
            RenderLastOrToggle(container, trigger, control, options);
        };
        container.Children.Add(trigger);
        FocusTargets.Add(trigger);

        if (open && options.Count > 0)
        {
            var tray = new Border
            {
                Background = _optionBrush,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(4)
            };
            var list = new StackPanel { Spacing = 2 };
            foreach (var option in options)
            {
                bool active = option.Id == control.SelectedOptionId;
                var item = new PlayerOverlayButton
                {
                    Style = _optionButtonStyle,
                    Height = 34,
                    Padding = new Thickness(10, 0, 10, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = active ? _actionBrush : _optionBrush,
                    Content = new TextBlock
                    {
                        Text = option.Label,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    IsEnabled = control.Enabled && !_busy
                };
                AutomationProperties.SetName(item, $"{option.Label}" + (active ? ", selected" : ""));
                item.Click += async (_, _) =>
                {
                    _openDropdownId = null;
                    await RunControlAsync(control.Id, JsonSerializer.SerializeToElement(option.Id));
                };
                list.Children.Add(item);
                FocusTargets.Add(item);
            }
            tray.Child = list;
            container.Children.Add(tray);
        }

        return container;
    }

    private VisionPlayerMenu? _lastRendered;

    internal void RenderMenu(VisionPlayerMenu? menu)
    {
        _lastRendered = menu;
        Render(menu);
    }

    private void RenderLastOrToggle(StackPanel _, PlayerOverlayButton __, VisionPlayerControl ___, IReadOnlyList<VisionPlayerControlOption> ____)
    {
        if (_lastRendered is not null) Render(_lastRendered);
    }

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
