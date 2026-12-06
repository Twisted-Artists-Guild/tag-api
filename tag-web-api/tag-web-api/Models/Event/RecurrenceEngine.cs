// <copyright file="RecurrenceEngine.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models
{
    using System.Text.Json;

    /// <summary>How an event repeats. Stored as JSON on the event.</summary>
    public class RecurrenceRule
    {
        public const int MaxOccurrences = 260;

        public const int DefaultHorizonDays = 365;

        // "Weekly" or "Monthly".
        public string Frequency { get; set; } = "Weekly";

        // Every N weeks or months.
        public int Interval { get; set; } = 1;

        // Weekly: the days it happens on (Monday..Sunday). Empty means the weekday of the first date.
        public List<string>? DaysOfWeek { get; set; }

        // Monthly: 1 to 4 for "the first..fourth", or -1 for "the last", on the weekday of the first date. Empty means the
        // same day of the month as the first date.
        public int? NthWeekday { get; set; }

        // Last date it can happen on, and/or the total number of occurrences (including the first).
        public DateTime? Until { get; set; }

        public int? Count { get; set; }
    }

    public readonly record struct OccurrenceSlot(DateTime Start, DateTime End, DateTime Doors);

    /// <summary>
    /// Turns a recurrence rule into dates. Pure and free of the database, so it is easy to test. Times are wall-clock
    /// (the same way event times are stored), so "6 PM every Wednesday" stays at 6 PM when the clocks change.
    /// </summary>
    public static class RecurrenceEngine
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

        public static RecurrenceRule? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<RecurrenceRule>(json, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static string Serialize(RecurrenceRule rule) => JsonSerializer.Serialize(rule);

        public static bool TryParseDay(string? name, out DayOfWeek day) =>
            Enum.TryParse(name?.Trim(), true, out day) && Enum.IsDefined(day);

        /// <summary>What is wrong with the rule for an event starting on this date, or null when it is fine.</summary>
        public static string? Validate(RecurrenceRule? rule, DateTime start)
        {
            if (rule == null)
            {
                return "Send the recurrence rule.";
            }

            var frequency = rule.Frequency?.Trim();
            var weekly = string.Equals(frequency, "Weekly", StringComparison.OrdinalIgnoreCase);
            var monthly = string.Equals(frequency, "Monthly", StringComparison.OrdinalIgnoreCase);
            if (!weekly && !monthly)
            {
                return "It must repeat weekly or monthly.";
            }

            if (rule.Interval is < 1 or > 12)
            {
                return "Repeat every 1 to 12 weeks or months.";
            }

            if (rule.Count is < 1 or > RecurrenceRule.MaxOccurrences)
            {
                return $"The number of events must be between 1 and {RecurrenceRule.MaxOccurrences}.";
            }

            if (rule.Until.HasValue && rule.Until.Value.Date < start.Date)
            {
                return "The last date can't be before the first.";
            }

            if (rule.Until.HasValue && (rule.Until.Value.Year < 2000 || rule.Until.Value.Year > 2100))
            {
                return "That date is not valid.";
            }

            if (weekly)
            {
                var days = new HashSet<DayOfWeek>();
                foreach (var name in rule.DaysOfWeek ?? new List<string>())
                {
                    if (!TryParseDay(name, out var day))
                    {
                        return $"'{name}' is not a day of the week.";
                    }

                    days.Add(day);
                }

                if (days.Count > 0 && !days.Contains(start.DayOfWeek))
                {
                    return "The first date must fall on one of the chosen days.";
                }
            }
            else if (rule.NthWeekday.HasValue && (rule.NthWeekday.Value is < -1 or 0 or > 4))
            {
                return "Choose the first to fourth week, or the last.";
            }

            return null;
        }

        /// <summary>All the occurrences of the rule, starting with the first, never more than the cap.</summary>
        public static List<OccurrenceSlot> Generate(DateTime start, DateTime end, DateTime? doors, RecurrenceRule rule)
        {
            var length = end - start;
            var doorsBefore = doors.HasValue && doors.Value <= start ? start - doors.Value : TimeSpan.Zero;
            var limit = Math.Min(rule.Count ?? RecurrenceRule.MaxOccurrences, RecurrenceRule.MaxOccurrences);
            var lastDate = rule.Until?.Date ?? start.Date.AddDays(RecurrenceRule.DefaultHorizonDays);
            var weekly = string.Equals(rule.Frequency?.Trim(), "Weekly", StringComparison.OrdinalIgnoreCase);

            var slots = new List<OccurrenceSlot>();
            foreach (var date in weekly ? WeeklyDates(start, rule) : MonthlyDates(start, rule))
            {
                if (date > lastDate || slots.Count >= limit)
                {
                    break;
                }

                var begin = DateTime.SpecifyKind(date + start.TimeOfDay, start.Kind);
                slots.Add(new OccurrenceSlot(begin, begin + length, begin - doorsBefore));
            }

            return slots;
        }

        private static IEnumerable<DateTime> WeeklyDates(DateTime start, RecurrenceRule rule)
        {
            var days = (rule.DaysOfWeek ?? new List<string>())
                .Where(name => TryParseDay(name, out _))
                .Select(name => { TryParseDay(name, out var day); return day; })
                .Distinct()
                .ToList();
            if (days.Count == 0)
            {
                days.Add(start.DayOfWeek);
            }

            // Weeks run Monday to Sunday, counted from the week of the first date.
            var weekStart = start.Date.AddDays(-(((int)start.DayOfWeek + 6) % 7));
            var order = days.OrderBy(d => ((int)d + 6) % 7).ToList();
            for (var week = 0; week < 60 * 12; week += Math.Max(rule.Interval, 1))
            {
                foreach (var day in order)
                {
                    var date = weekStart.AddDays((week * 7) + (((int)day + 6) % 7));
                    if (date >= start.Date)
                    {
                        yield return date;
                    }
                }
            }
        }

        private static IEnumerable<DateTime> MonthlyDates(DateTime start, RecurrenceRule rule)
        {
            var first = new DateTime(start.Year, start.Month, 1);
            for (var month = 0; month < 12 * 40; month += Math.Max(rule.Interval, 1))
            {
                var monthStart = first.AddMonths(month);
                DateTime? date = null;
                if (rule.NthWeekday is int nth)
                {
                    date = NthWeekdayOf(monthStart, start.DayOfWeek, nth);
                }
                else if (start.Day <= DateTime.DaysInMonth(monthStart.Year, monthStart.Month))
                {
                    // A month with no such day (the 31st) is skipped.
                    date = monthStart.AddDays(start.Day - 1);
                }

                if (date.HasValue && date.Value >= start.Date)
                {
                    yield return date.Value;
                }
            }
        }

        private static DateTime? NthWeekdayOf(DateTime monthStart, DayOfWeek day, int nth)
        {
            var daysInMonth = DateTime.DaysInMonth(monthStart.Year, monthStart.Month);
            if (nth == -1)
            {
                var last = monthStart.AddDays(daysInMonth - 1);
                return last.AddDays(-(((int)last.DayOfWeek - (int)day + 7) % 7));
            }

            var firstMatch = monthStart.AddDays(((int)day - (int)monthStart.DayOfWeek + 7) % 7);
            var result = firstMatch.AddDays(7 * (nth - 1));
            return result.Month == monthStart.Month ? result : null;
        }

        /// <summary>The real UTC moment of a wall-clock time in a zone, or null when the zone is unknown.</summary>
        public static DateTime? ToUtcInZone(DateTime wallClock, string? timeZoneId)
        {
            if (string.IsNullOrWhiteSpace(timeZoneId))
            {
                return null;
            }

            try
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
                var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);

                // A time that doesn't exist (the clocks jumped forward) is taken an hour later.
                if (zone.IsInvalidTime(unspecified))
                {
                    unspecified = unspecified.AddHours(1);
                }

                return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(unspecified, zone), DateTimeKind.Utc);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                return null;
            }
        }
    }
}
