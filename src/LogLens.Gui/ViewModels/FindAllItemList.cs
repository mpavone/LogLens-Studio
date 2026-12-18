using LogLens.Core.Viewing;
using System.Collections;
using System.Collections.Specialized;
using LogLens.Gui.TextView;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The results of one find-all as a virtualized, read-only list for the panel (UI thread): items are made on demand
/// from the matching lines of a <see cref="FilteredRowSource"/> (only the realized ones exist, a bounded number is
/// kept), and the list grows by <see cref="Grow"/>, which raises one <see cref="NotifyCollectionChangedAction.Add"/>
/// per batch.
/// </summary>
public sealed class FindAllItemList : IReadOnlyList<FindAllItem>, IList, INotifyCollectionChanged
{
    /// <summary>Most items kept for reuse (realized rows keep their preview while they stay on screen).</summary>
    private const int MaxCachedItems = 4096;

    private readonly FilteredRowSource? _lines;
    private readonly Action<FindAllItem>? _loadPreview;
    private readonly Func<long, string?>? _label;
    private readonly Dictionary<int, FindAllItem> _cache = new();
    private int _count;

    /// <param name="lines">The lines of the items.</param>
    /// <param name="loadPreview">Loads an item's preview.</param>
    /// <param name="label">An item's label from its line (null: the 1-based line number).</param>
    internal FindAllItemList(FilteredRowSource? lines, Action<FindAllItem>? loadPreview, Func<long, string?>? label = null)
    {
        _lines = lines;
        _loadPreview = loadPreview;
        _label = label;
    }

    /// <summary>An empty list (no results).</summary>
    internal static FindAllItemList Empty => new(null, null);

    public int Count => _count;

    public FindAllItem this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count || _lines is null) throw new ArgumentOutOfRangeException(nameof(index));
            if (_cache.TryGetValue(index, out var item)) return item;
            if (_cache.Count >= MaxCachedItems) _cache.Clear();
            long line = _lines.DocumentLine(index);
            item = new FindAllItem(line, _loadPreview, _label?.Invoke(line));
            _cache[index] = item;
            return item;
        }
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    /// <summary>Shows the rows of the source up to <paramref name="count"/> (one notification for the batch).</summary>
    internal void Grow(long count)
    {
        if (_lines is null) return;
        int n = (int)Math.Min(Math.Min(count, _lines.RowCount), int.MaxValue);
        if (n <= _count) return;
        int start = _count;
        _count = n;
        CollectionChanged?.Invoke(this,
            new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, new Range(this, start, n - start), start));
    }

    public IEnumerator<FindAllItem> GetEnumerator()
    {
        for (int i = 0; i < _count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // ---- Read-only IList (lets the list controls index the items instead of copying them) ----

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    bool IList.IsFixedSize => false;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    bool IList.Contains(object? value) => ((IList)this).IndexOf(value) >= 0;
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();

    void ICollection.CopyTo(Array array, int index)
    {
        for (int i = 0; i < _count; i++) array.SetValue(this[i], index + i);
    }

    int IList.IndexOf(object? value)
    {
        if (value is not FindAllItem item || _lines is null) return -1;
        long row = _lines.RowOfLine(item.DocumentLine);
        return row >= 0 && row < _count && _lines.DocumentLine(row) == item.DocumentLine ? (int)row : -1;
    }

    /// <summary>The items of one added batch, made on demand.</summary>
    private sealed class Range(FindAllItemList owner, int start, int count) : IList
    {
        public object? this[int index]
        {
            get => (uint)index < (uint)count ? owner[start + index] : throw new ArgumentOutOfRangeException(nameof(index));
            set => throw new NotSupportedException();
        }

        public int Count => count;
        public bool IsFixedSize => true;
        public bool IsReadOnly => true;
        public bool IsSynchronized => false;
        public object SyncRoot => this;
        public int Add(object? value) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public bool Contains(object? value) => IndexOf(value) >= 0;

        public int IndexOf(object? value)
        {
            int i = ((IList)owner).IndexOf(value);
            return i >= start && i < start + count ? i - start : -1;
        }

        public void Insert(int index, object? value) => throw new NotSupportedException();
        public void Remove(object? value) => throw new NotSupportedException();
        public void RemoveAt(int index) => throw new NotSupportedException();

        public void CopyTo(Array array, int index)
        {
            for (int i = 0; i < count; i++) array.SetValue(owner[start + i], index + i);
        }

        public IEnumerator GetEnumerator()
        {
            for (int i = 0; i < count; i++) yield return owner[start + i];
        }
    }
}
