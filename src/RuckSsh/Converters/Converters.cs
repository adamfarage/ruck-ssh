using System.Collections;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using RuckSsh.Models;

namespace RuckSsh.Converters;

/// <summary>null or "" → Collapsed (Invert flips it).</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var empty = value is null || value is string { Length: 0 };
        return empty ^ Invert ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>TreeViewItem → left padding by depth, so selection highlights the full row.</summary>
public sealed class TreeIndentConverter : IValueConverter
{
    public double Indent { get; set; } = 16;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var depth = 0;
        for (var parent = ItemsControl.ItemsControlFromItemContainer(value as DependencyObject);
             parent is TreeViewItem item;
             parent = ItemsControl.ItemsControlFromItemContainer(item))
            depth++;
        return new Thickness(4 + depth * Indent, 0, 8, 0);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>The tree's display order for one folder's children (or the top level): hosts first, then folders, then
/// the live folders, each group in its saved order. A sorted view of the collection: the collection itself, and so
/// config.json and where Move puts things, keeps its order.</summary>
public sealed class HostsFirstConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not ObservableCollection<ConnectionNode> nodes) return value;
        var view = (ListCollectionView)CollectionViewSource.GetDefaultView(nodes);
        view.CustomSort ??= new Order(nodes);
        return view;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();

    private sealed class Order(ObservableCollection<ConnectionNode> nodes) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            var rank = Rank(x).CompareTo(Rank(y));
            return rank != 0 ? rank : nodes.IndexOf((ConnectionNode)x!).CompareTo(nodes.IndexOf((ConnectionNode)y!));
        }

        private static int Rank(object? node) => node is LiveFolder ? 2 : node is FolderNode ? 1 : 0;
    }
}
