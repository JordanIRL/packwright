namespace Packwright.Core.Validation;

/// <summary>
/// Keeps what the last few scripts gave. The same script is read by the editor, by the checks after every change and when
/// the package is written, and reading a long one takes long enough to notice.
/// </summary>
/// <param name="capacity">How many results to keep.</param>
/// <param name="maxLength">How many characters all the kept scripts can have together. A parsed script takes many times its length in memory.</param>
internal sealed class RecentResults<TKey, TResult>(int capacity, int maxLength)
    where TKey : notnull
{
    private readonly LinkedList<(TKey Key, int Length, TResult Result)> _results = new();
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, int Length, TResult Result)>> _byKey = [];
    private readonly Lock _lock = new();
    private int _length;

    /// <summary>The result for a key, worked out only when it isn't kept. Two callers at the same time can both work it out.</summary>
    /// <param name="length">How long the script is.</param>
    public TResult Get(TKey key, int length, Func<TResult> create)
    {
        lock (_lock)
        {
            if (_byKey.TryGetValue(key, out var kept))
            {
                _results.Remove(kept);
                _results.AddFirst(kept);
                return kept.Value.Result;
            }
        }

        var result = create();
        if (length > maxLength)
        {
            return result;
        }

        lock (_lock)
        {
            if (!_byKey.ContainsKey(key))
            {
                _byKey[key] = _results.AddFirst((key, length, result));
                _length += length;
                while (_results.Count > capacity || _length > maxLength)
                {
                    var last = _results.Last!;
                    _results.RemoveLast();
                    _byKey.Remove(last.Value.Key);
                    _length -= last.Value.Length;
                }
            }
        }

        return result;
    }
}
