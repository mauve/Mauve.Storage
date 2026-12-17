namespace Mauve.Storage.TestSupport;

/// <summary>Collection assertions that MSTest's <c>Assert</c> does not provide.</summary>
internal static class Check
{
    /// <summary>Runs <paramref name="inspector"/> on every element of <paramref name="collection"/>.</summary>
    public static void All<T>(IEnumerable<T> collection, Action<T> inspector)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(inspector);
        foreach (var item in collection)
        {
            inspector(item);
        }
    }

    /// <summary>Requires exactly one element per inspector, in order, and runs each inspector on its element.</summary>
    public static void Collection<T>(IEnumerable<T> collection, params Action<T>[] inspectors)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(inspectors);
        var items = collection.ToArray();
        Assert.HasCount(inspectors.Length, items);
        for (var index = 0; index < inspectors.Length; index++)
        {
            inspectors[index](items[index]);
        }
    }
}
