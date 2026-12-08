using System.Globalization;

namespace BitSprint.Services;

public static class DeadlineTime
{
    public static string Format(DateOnly date, TimeOnly? time, string dateFormat = "yyyy-MM-dd") =>
        date.ToString(dateFormat, CultureInfo.CurrentCulture)
        + (time.HasValue ? " · " + time.Value.ToString("h:mm tt", CultureInfo.InvariantCulture) : string.Empty);

    public static string ToIso(DateOnly date, TimeOnly? time) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        + (time.HasValue ? "T" + time.Value.ToString("HH:mm", CultureInfo.InvariantCulture) : string.Empty);
}
