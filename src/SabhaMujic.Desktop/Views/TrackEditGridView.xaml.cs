using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using SabhaMujic.Desktop.ViewModels.Editing;

namespace SabhaMujic.Desktop.Views;

/// <summary>
/// Edit mode grid (Library and playlists). The category columns scroll sideways together (header and every row) with
/// the scroll bar under the grid, Shift+wheel, or by tabbing to a tick box that is out of view; the check box, title
/// and artist columns stay put.
/// </summary>
public partial class TrackEditGridView : UserControl
{
    /// <summary>Width of one category column.</summary>
    public const double CellWidth = 112;

    /// <summary>Longest category name shown in a header before it is trimmed (the full name is the tooltip).</summary>
    public const double CellTextWidth = 84;

    public static readonly DependencyProperty CellsOffsetProperty = DependencyProperty.Register(
        nameof(CellsOffset), typeof(double), typeof(TrackEditGridView), new PropertyMetadata(0d));

    public static readonly DependencyProperty TextColumnWidthProperty = DependencyProperty.Register(
        nameof(TextColumnWidth), typeof(GridLength), typeof(TrackEditGridView), new PropertyMetadata(new GridLength(440)));

    private TrackEditGrid? _grid;

    public TrackEditGridView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as TrackEditGrid);
    }

    /// <summary>How far the category columns are scrolled to the left.</summary>
    public double CellsOffset
    {
        get => (double)GetValue(CellsOffsetProperty);
        set => SetValue(CellsOffsetProperty, value);
    }

    /// <summary>Width of the title + artist column.</summary>
    public GridLength TextColumnWidth
    {
        get => (GridLength)GetValue(TextColumnWidthProperty);
        set => SetValue(TextColumnWidthProperty, value);
    }

    private void Attach(TrackEditGrid? grid)
    {
        if (_grid is not null)
        {
            _grid.Columns.CollectionChanged -= OnColumnsChanged;
        }

        _grid = grid;
        if (_grid is not null)
        {
            _grid.Columns.CollectionChanged += OnColumnsChanged;
        }

        UpdateScroll();
    }

    private void OnColumnsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateScroll();

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e) => UpdateScroll();

    private void UpdateScroll()
    {
        var viewport = HeaderViewport.ActualWidth;
        var content = (_grid?.Columns.Count ?? 0) * CellWidth;
        var max = Math.Max(0, content - viewport);
        CellsScroll.Maximum = max;
        CellsScroll.ViewportSize = Math.Max(1, viewport);
        CellsScroll.LargeChange = Math.Max(CellWidth, viewport - CellWidth);
        CellsScroll.SmallChange = CellWidth;
        CellsScroll.Visibility = max > 0 ? Visibility.Visible : Visibility.Collapsed;
        CellsScroll.Value = Math.Clamp(CellsScroll.Value, 0, max);
    }

    private void OnCellsScrolled(object sender, RoutedPropertyChangedEventArgs<double> e) => CellsOffset = e.NewValue;

    /// <summary>Shift + wheel scrolls the category columns sideways.</summary>
    private void OnRowsMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Shift && CellsScroll.Maximum > 0)
        {
            CellsScroll.Value = Math.Clamp(CellsScroll.Value - (e.Delta / 120d * CellWidth), 0, CellsScroll.Maximum);
            e.Handled = true;
        }
    }

    /// <summary>Tabbing keeps the focused row and tick box in view (rows outside the viewport are not created).</summary>
    private void OnRowsGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is not DependencyObject focused)
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(RowList, focused) is ListBoxItem row)
        {
            row.BringIntoView();
        }

        if (focused is FrameworkElement { DataContext: CategoryCell cell } && _grid is not null)
        {
            var index = _grid.Columns.IndexOf(cell.Column);
            if (index < 0)
            {
                return;
            }

            var left = index * CellWidth;
            var right = left + CellWidth;
            var viewport = HeaderViewport.ActualWidth;
            if (left < CellsScroll.Value)
            {
                CellsScroll.Value = left;
            }
            else if (right > CellsScroll.Value + viewport)
            {
                CellsScroll.Value = Math.Min(CellsScroll.Maximum, right - viewport);
            }
        }
    }

    private void OnAddCategoryMenu(object sender, RoutedEventArgs e) => OpenMenu(sender);

    private void OnRemoveCategoryMenu(object sender, RoutedEventArgs e) => OpenMenu(sender);

    private void OpenMenu(object sender)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.DataContext = DataContext;
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }
}
