using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using EasyPDF.Pdf;
using EasyPDF.Resources;

namespace EasyPDF.Views;

public partial class MainWindow
{
    private TextBox? _inlineText;
    private PageObject? _editingRun;
    internal TextBox? InlineText => _inlineText;

    private void ShowTextEditor(PageObject run, Point click)
    {
        if (_document == null || View.Tool != EditTool.Type) return;
        var box = new TextBox
        {
            Style = (Style)FindResource("AppTextBoxStyle"),
            Text = run.Text ?? "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxLength = 16384,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Padding = new Thickness(4, 2, 4, 2),
            BorderBrush = (Brush)FindResource("AccentBrush"),
            ToolTip = Strings.Edit_TypeHelp,
        };
        System.Windows.Automation.AutomationProperties.SetName(box, Strings.Edit_Type);
        _inlineText = box;
        _editingRun = run;
        ViewerArea.Children.Add(box);
        View.ViewChanged += PositionEditor;
        PositionEditor(null, EventArgs.Empty);
        box.LostKeyboardFocus += OnEditorBlur;
        box.Focus();
        box.UpdateLayout();
        if (run.Text is { Length: > 0 })
        {
            var ratio = Math.Clamp((click.X - run.Bounds.Left) / Math.Max(1, run.Bounds.Width), 0, 1);
            box.CaretIndex = (int)Math.Round(box.Text.Length * ratio);
        }
        UpdateEditBar();
    }

    private void PositionEditor(object? sender, EventArgs e)
    {
        if (_document == null || _inlineText is not { } box || _editingRun is not { } run || View.Layout == null) return;
        var size = _document.PageSizes[run.Page];
        var anchor = View.ViewPointOf(run.Page, run.Bounds.Left / size.Width, run.Bounds.Top / size.Height);
        var point = View.TranslatePoint(anchor, ViewerArea);
        var scale = View.Layout.Scale / View.Dpi;
        var width = Math.Max(100, ViewerArea.ActualWidth - 20);
        var height = Math.Max(40, ViewerArea.ActualHeight - 20);
        box.FontSize = Math.Clamp(run.Em * scale, 12, 72);
        box.MaxWidth = width;
        box.MaxHeight = height;
        box.MinWidth = Math.Clamp(run.Bounds.Width * scale + 22, Math.Min(160, width), width);
        var x = Math.Clamp(point.X - 5, 0, width - box.MinWidth);
        var y = Math.Clamp(point.Y - box.FontSize * .2 - 4, 0, Math.Max(0, height - box.FontSize * 1.5));
        box.Margin = new Thickness(x, y, 0, 0);
        box.MaxWidth = width - x;
        box.MaxHeight = height - y;
    }

    private void OnEditorBlur(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus != null) FinishTextEdit(true);
    }

    internal void FinishTextEdit(bool apply)
    {
        if (_inlineText is not { } box || _editingRun is not { } run) return;
        _inlineText = null;
        _editingRun = null;
        View.ViewChanged -= PositionEditor;
        box.LostKeyboardFocus -= OnEditorBlur;
        ViewerArea.Children.Remove(box);
        if (apply) View.ReplaceText(run, box.Text);
        UpdateEditBar();
    }

    private void OnContentChanged(int page)
    {
        _thumbnails?.Invalidate(page);
        if (SearchBox.Text.Length != 0) StartSearch(immediate: true, reveal: false);
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e) => View.DeleteObject();

    private void OnColourClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ColourButton, Placement = PlacementMode.Bottom };
        foreach (var color in new[] { Colors.Black, Colors.Firebrick, Colors.RoyalBlue, Colors.ForestGreen, Colors.DarkOrange, Colors.White })
        {
            var brush = new SolidColorBrush(color);
            var item = new MenuItem
            {
                Header = new Border { Width = 72, Height = 14, Background = brush, BorderThickness = new Thickness(1), BorderBrush = Brushes.Gray },
                IsChecked = color == (View.SelectedObject?.Color ?? View.DrawingInk),
            };
            System.Windows.Automation.AutomationProperties.SetName(item, color.ToString());
            item.Click += (_, _) =>
            {
                if (View.SelectedObject != null) { View.StyleSelection(color); return; }
                View.DrawingInk = color;
                InkSample.Fill = brush;
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private double ToolWeight(bool text) => text ? View.SelectedObject?.Em ?? View.TextSize
        : View.SelectedObject?.Thickness ?? View.DrawingWidth;

    private void OnWeightClick(object sender, RoutedEventArgs e)
    {
        var text = View.Tool == EditTool.Type || View.SelectedObject?.Text != null;
        var menu = new ContextMenu { PlacementTarget = WeightButton, Placement = PlacementMode.Bottom };
        foreach (var size in text ? new double[] { 8, 10, 12, 14, 16, 18, 24, 36, 48, 72 } : new double[] { .5, 1, 2, 3, 5, 8 })
        {
            var item = new MenuItem { Header = $"{size} pt", IsChecked = Math.Abs(size - ToolWeight(text)) < .001 };
            item.Click += (_, _) =>
            {
                if (View.SelectedObject != null) { View.StyleSelection(null, size); return; }
                if (text) View.TextSize = size;
                else View.DrawingWidth = size;
                UpdateEditBar();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }
}
