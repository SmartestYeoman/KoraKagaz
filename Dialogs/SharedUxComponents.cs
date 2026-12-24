using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace KoraKagaz;

/// <summary>
/// Reusable smooth drag-and-drop row reordering + external File Explorer drop behavior for any ListBox
/// backed by an ObservableCollection. Used across Merge PDFs, Annexure Compiler, Images-to-PDF,
/// Office-to-PDF, and Batch Studio so every file-stacking UI feels responsive and consistent.
/// </summary>
internal static class ListBoxDragReorderBehavior
{
    private const string InternalDragFormat = "KoraKagaz.ListBoxReorderIndex";

    public static void Attach<T>(
        ListBox listBox,
        ObservableCollection<T> items,
        Action? onReordered = null,
        Action<string[]>? onExternalFilesDropped = null)
    {
        listBox.AllowDrop = true;
        listBox.HorizontalContentAlignment = HorizontalAlignment.Stretch;

        Point dragStartPt = default;
        int dragSourceIdx = -1;
        ListBoxItem? lastHighlightedItem = null;

        void ClearHighlight()
        {
            if (lastHighlightedItem is not null)
            {
                lastHighlightedItem.BorderThickness = new Thickness(0);
                lastHighlightedItem.BorderBrush = Brushes.Transparent;
                lastHighlightedItem = null;
            }
        }

        listBox.PreviewMouseLeftButtonDown += (_, e) =>
        {
            dragStartPt = e.GetPosition(listBox);
            ListBoxItem? item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
            dragSourceIdx = item is not null ? listBox.ItemContainerGenerator.IndexFromContainer(item) : -1;
        };

        listBox.PreviewMouseLeftButtonUp += (_, _) =>
        {
            dragSourceIdx = -1;
            ClearHighlight();
        };

        listBox.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || dragSourceIdx < 0 || dragSourceIdx >= items.Count)
                return;
            Vector diff = e.GetPosition(listBox) - dragStartPt;
            if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            int src = dragSourceIdx;
            dragSourceIdx = -1;
            var data = new DataObject(InternalDragFormat, src);
            try
            {
                DragDrop.DoDragDrop(listBox, data, DragDropEffects.Move);
            }
            finally
            {
                ClearHighlight();
            }
        };

        listBox.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(InternalDragFormat))
            {
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
                ListBoxItem? targetItem = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
                if (!ReferenceEquals(targetItem, lastHighlightedItem))
                {
                    ClearHighlight();
                    if (targetItem is not null)
                    {
                        lastHighlightedItem = targetItem;
                        targetItem.BorderThickness = new Thickness(0, 2, 0, 0);
                        targetItem.SetResourceReference(Control.BorderBrushProperty, "KoraKagazAccentBrush");
                    }
                }
            }
            else if (onExternalFilesDropped is not null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
        };

        listBox.DragLeave += (_, _) => ClearHighlight();

        listBox.Drop += (_, e) =>
        {
            ClearHighlight();
            if (e.Data.GetDataPresent(InternalDragFormat) && e.Data.GetData(InternalDragFormat) is int srcIdx)
            {
                e.Handled = true;
                if (srcIdx < 0 || srcIdx >= items.Count) return;

                ListBoxItem? targetItem = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
                int dstIdx = targetItem is not null
                    ? listBox.ItemContainerGenerator.IndexFromContainer(targetItem)
                    : items.Count - 1;
                if (dstIdx < 0) dstIdx = items.Count - 1;
                dstIdx = Math.Clamp(dstIdx, 0, items.Count - 1);

                if (srcIdx != dstIdx)
                {
                    items.Move(srcIdx, dstIdx);
                    listBox.SelectedIndex = dstIdx;
                    onReordered?.Invoke();
                }
                return;
            }

            if (onExternalFilesDropped is not null &&
                e.Data.GetDataPresent(DataFormats.FileDrop) &&
                e.Data.GetData(DataFormats.FileDrop) is string[] files &&
                files.Length > 0)
            {
                e.Handled = true;
                onExternalFilesDropped(files);
            }
        };
    }

    public static FrameworkElementFactory BuildDragGripFactory()
    {
        var grip = new FrameworkElementFactory(typeof(TextBlock));
        grip.SetValue(TextBlock.TextProperty, "⋮⋮");
        grip.SetValue(TextBlock.FontSizeProperty, 13.0);
        grip.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        grip.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        grip.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        grip.SetValue(UIElement.OpacityProperty, 0.45);
        grip.SetValue(FrameworkElement.CursorProperty, Cursors.SizeAll);
        grip.SetValue(FrameworkElement.ToolTipProperty, "Drag up or down to reorder");
        return grip;
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
