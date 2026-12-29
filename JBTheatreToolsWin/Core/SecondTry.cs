namespace JBTheatreTools;

/// <summary>One more go for a slot of a batch whose download failed on the way (never one that failed its check, or was
/// cancelled). Asked before the pause and again after it, whether the slot is still wanted: Stop, show lock, a hold, an app's
/// own show lock, a removal or an update made meanwhile all end it there. The same on the Mac (SecondTry.swift).</summary>
public static class SecondTry
{
    public enum Outcome
    {
        /// <summary>The first try stands, whatever it came to.</summary>
        NotNeeded,
        /// <summary>Nobody wants the slot any more, so it isn't tried again.</summary>
        LeftOut,
        /// <summary>It was tried again, and that try says how it went.</summary>
        Tried,
    }

    public static async Task<Outcome> RunAsync(bool worthIt, Func<bool> wanted, Func<Task> pause, Func<Task> again)
    {
        if (!worthIt) return Outcome.NotNeeded;
        if (!wanted()) return Outcome.LeftOut;
        await pause();
        if (!wanted()) return Outcome.LeftOut;
        await again();
        return Outcome.Tried;
    }

    /// <summary>How one try ended, as far as the batch's own count goes.</summary>
    public enum End
    {
        Failed, Offline,
        /// <summary>Installed, or an open app left for later.</summary>
        Settled,
        /// <summary>Cancelled, held or locked on the way: it says nothing about the slot, so the try before it still counts.</summary>
        Nothing,
    }

    /// <summary>What the batch makes of the two. A real failure counts, unless a second try put it right or the app was
    /// <paramref name="installed"/> all the same (from its row, or by another launcher, during the pause); "no internet" ends
    /// the batch only when it is the last word on a slot that is still wanted. <paramref name="elsewhere"/>: its row's Retry was
    /// pressed during the pause and that install is still going. It says how it ends, whether or not the batch still wanted the
    /// slot, so the batch counts nothing.</summary>
    public static (bool Failed, bool Offline) Settle(End first, Outcome outcome, End last, bool installed, bool elsewhere = false)
    {
        if (elsewhere) return (false, false);
        bool tried = outcome == Outcome.Tried;
        bool failed = tried && last is (End.Failed or End.Settled) ? last == End.Failed : first == End.Failed;
        return (failed && !installed, outcome != Outcome.LeftOut && (tried ? last : first) == End.Offline);
    }
}
