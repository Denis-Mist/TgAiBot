using System.Globalization;

namespace TgAiBot.Core;

/// <summary>
/// Moscow time (UTC+3, no daylight saving). The admin panel, feedback timestamps and the monthly
/// spend counter all use this clock, so a container left on UTC still rolls the month at midnight in Moscow.
/// </summary>
public static class MoscowTime
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(3);

    public static DateTimeOffset FromUtc(DateTimeOffset instant) => instant.ToUniversalTime().ToOffset(Offset);

    public static DateTimeOffset Now(TimeProvider time) => FromUtc(time.GetUtcNow());

    public static string YearMonth(TimeProvider time) =>
        Now(time).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public static string Format(DateTimeOffset instant, string format) =>
        FromUtc(instant).ToString(format, CultureInfo.InvariantCulture);
}
