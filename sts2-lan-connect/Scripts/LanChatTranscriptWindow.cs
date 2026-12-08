namespace Sts2LanConnect.Scripts;

internal static class LanChatTranscriptWindow
{
    // Both producers keep a FIFO of immutable entry instances. Find the old
    // suffix still at the start of the new snapshot after the cap evicts entries.
    public static int SuffixInNewWindow<T>(IReadOnlyList<T> oldEntries, IReadOnlyList<T> entries) where T : class
    {
        if (entries.Count == 0)
            return 0;

        for (int first = Math.Max(0, oldEntries.Count - entries.Count); first < oldEntries.Count; first++)
        {
            if (!ReferenceEquals(oldEntries[first], entries[0]))
                continue;

            int kept = oldEntries.Count - first;
            int matching = 1;
            while (matching < kept && ReferenceEquals(oldEntries[first + matching], entries[matching]))
                matching++;
            if (matching == kept)
                return kept;
        }

        return 0;
    }
}
