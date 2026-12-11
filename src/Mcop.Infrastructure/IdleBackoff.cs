namespace Mcop.Infrastructure;

/// <summary>Gedeelde grenzen voor de pollende hosted loops.</summary>
public static class HostedLoopPolicy
{
    /// <summary>
    /// Bovengrens voor de idle-wachttijd van een pollende lus. Ruim onder de
    /// laagst instelbare <c>MCOP_READINESS_HOSTED_LOOP_STALE_SECONDS</c> (5 s),
    /// zodat backoff nooit een loop als stale kan laten rapporteren.
    /// </summary>
    public static readonly TimeSpan MaximumIdleDelay = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Deterministische exponentiële wachttijd voor pollende achtergrondlussen.
/// Een lege claim verdubbelt de wachttijd tot het maximum; zodra er weer werk is
/// valt de lus terug op de minimale latency. Zo blijft een idle appliance rustig
/// zonder dat de eerste claim na stilte trager wordt.
/// </summary>
public sealed class IdleBackoff
{
    private readonly TimeSpan minimum;
    private readonly TimeSpan maximum;
    private TimeSpan current;

    public IdleBackoff(TimeSpan minimum, TimeSpan maximum)
    {
        if (minimum <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minimum),
                "De minimale pollwachttijd moet groter zijn dan nul.");
        }

        if (maximum < minimum)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximum),
                "De maximale pollwachttijd mag niet kleiner zijn dan de minimale.");
        }

        this.minimum = minimum;
        this.maximum = maximum;
        current = minimum;
    }

    /// <summary>De wachttijd die een volgende lege iteratie zou aanhouden.</summary>
    public TimeSpan Current => current;

    /// <summary>Zet de lus terug op minimale latency nadat er werk is gevonden.</summary>
    public void Reset() => current = minimum;

    /// <summary>Levert de huidige wachttijd en verdubbelt daarna tot het maximum.</summary>
    public TimeSpan Next()
    {
        var delay = current;
        var doubled = current + current;
        current = doubled > maximum ? maximum : doubled;
        return delay;
    }
}
