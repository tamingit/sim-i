// QWCCVTDT, Convert Date and Time Format: a date and time from one format to another, as an IBM i's API does it.
//
//   CALL QWCCVTDT (input format, input, output format, output, error code)
//
// Formats: *CURRENT (input only: now), *JOB and *SYSVAL (as *MDY), *YMD, *MDY, *DMY (CYYMMDD and the like, C 0 for 19xx
// and 1 for 20xx), *JUL (CYYDDD), *YYMD, *MDYY, *DMYY (four-digit years) and *LONGJUL (YYYYDDD). Each is followed by the
// time, HHMMSSmmm. A time left off the input (a program that passes only the date) is midnight.

using System.Buffers.Binary;
using System.Globalization;
using SimI.Rpg;

namespace SimI;

public sealed partial class Machine
{
    /// <summary>The date part of each format QWCCVTDT has, as .NET formats it; C is the century digit.</summary>
    private static readonly Dictionary<string, string> DateFormats = new()
    {
        ["*YMD"] = "CyyMMdd", ["*MDY"] = "CMMddyy", ["*DMY"] = "CddMMyy", ["*JUL"] = "Cyyddd",
        ["*YYMD"] = "yyyyMMdd", ["*MDYY"] = "MMddyyyy", ["*DMYY"] = "ddMMyyyy", ["*LONGJUL"] = "yyyyddd",
    };

    /// <summary>Runs QWCCVTDT on the caller's parameters. A date that isn't one goes to the error code, or ends the call (CPF1060).</summary>
    private void ConvertDateTime(IReadOnlyList<Cell> arguments)
    {
        string Text(int i) => i < arguments.Count ? Values.ToText(arguments[i].Get()) : "";
        string Format(int i) => Text(i).Trim().ToUpperInvariant() is "*JOB" or "*SYSVAL" ? "*MDY" : Text(i).Trim().ToUpperInvariant();
        var (inFormat, outFormat) = (Format(0), Format(2));
        try
        {
            if (arguments.Count < 4) throw new ApiError("CPF3C1D", "QWCCVTDT needs the input format, input, output format and output.");
            if (outFormat == "*CURRENT" || !DateFormats.ContainsKey(outFormat)) throw new ApiError("CPF1057", $"Output format {outFormat} not valid.");
            var when = inFormat == "*CURRENT" ? DateTime.Now
                : DateFormats.TryGetValue(inFormat, out var pattern) ? Parse(Text(1), pattern)
                : throw new ApiError("CPF1057", $"Input format {inFormat} not valid.");
            arguments[3].Set(Write(when, DateFormats[outFormat]));
        }
        catch (ApiError e)
        {
            // An error code with room (bytes provided above 8) gets the message id; otherwise the call ends in error.
            if (arguments.Count > 4 && ErrorCode(arguments[4], e.Id)) return;
            throw new RpgHalt(e.Message, e.Id);
        }
    }

    private sealed class ApiError(string id, string message) : Exception(message)
    {
        public string Id { get; } = id;
    }

    /// <summary>The date and time an input in this date format (then HHMMSSmmm) is.</summary>
    private static DateTime Parse(string input, string pattern)
    {
        var width = pattern.Length;
        var digits = input.Length >= width ? input[..width] : input.PadRight(width);
        if (!digits.All(char.IsAsciiDigit)) throw new ApiError("CPF1060", "Date not valid.");
        var century = 0;
        if (pattern[0] == 'C')
        {
            century = digits[0] - '0';
            if (century > 1) throw new ApiError("CPF1060", "Date not valid.");
            (digits, pattern) = (digits[1..], pattern[1..]);
        }
        // Two-digit years are 19yy with century 0 and 20yy with 1.
        var full = pattern.Contains("yyyy") ? (digits, pattern) : TwoDigitYear(digits, pattern, century);
        var julian = pattern.Contains("ddd");
        DateTime date;
        if (julian)
        {
            var at = full.pattern.IndexOf("yyyy", StringComparison.Ordinal);
            var dayAt = full.pattern.IndexOf("ddd", StringComparison.Ordinal);
            var year = int.Parse(full.digits.Substring(at, 4), CultureInfo.InvariantCulture);
            var day = int.Parse(full.digits.Substring(dayAt, 3), CultureInfo.InvariantCulture);
            if (year < 1 || day < 1 || day > (DateTime.IsLeapYear(year) ? 366 : 365)) throw new ApiError("CPF1060", "Date not valid.");
            date = new DateTime(year, 1, 1).AddDays(day - 1);
        }
        else if (!DateTime.TryParseExact(full.digits, full.pattern, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            throw new ApiError("CPF1060", "Date not valid.");
        // The time, when it's there and is one; midnight when it isn't (a date passed alone).
        var time = input.Length > width ? input[width..] : "";
        time = time.Length >= 9 ? time[..9] : time;
        if (time.Length >= 6 && time[..6].All(char.IsAsciiDigit))
        {
            var (h, m, s) = (int.Parse(time[..2], CultureInfo.InvariantCulture), int.Parse(time[2..4], CultureInfo.InvariantCulture), int.Parse(time[4..6], CultureInfo.InvariantCulture));
            if (h > 23 || m > 59 || s > 59) throw new ApiError("CPF1061", "Time not valid.");
            var ms = time.Length == 9 && time[6..].All(char.IsAsciiDigit) ? int.Parse(time[6..], CultureInfo.InvariantCulture) : 0;
            date = date.Add(new TimeSpan(0, h, m, s, ms));
        }
        return date;
    }

    /// <summary>A two-digit year's digits and pattern made a four-digit year's, by the century digit.</summary>
    private static (string digits, string pattern) TwoDigitYear(string digits, string pattern, int century)
    {
        var at = pattern.IndexOf("yy", StringComparison.Ordinal);
        return (digits[..at] + (19 + century).ToString(CultureInfo.InvariantCulture) + digits[at..], pattern[..at] + "yy" + pattern[at..]);
    }

    /// <summary>A date and time in a date format, then HHMMSSmmm, with its century digit when it has one.</summary>
    private static string Write(DateTime when, string pattern)
    {
        var century = pattern[0] == 'C';
        if (century && when.Year is < 1900 or > 2099) throw new ApiError("CPF1060", "Date not valid.");
        var body = century ? pattern[1..] : pattern;
        var date = body.Contains("ddd")
            ? body.Replace("yyyy", when.Year.ToString("0000", CultureInfo.InvariantCulture)).Replace("yy", (when.Year % 100).ToString("00", CultureInfo.InvariantCulture))
                .Replace("ddd", when.DayOfYear.ToString("000", CultureInfo.InvariantCulture))
            : when.ToString(body, CultureInfo.InvariantCulture);
        return (century ? (when.Year >= 2000 ? "1" : "0") : "") + date + when.ToString("HHmmssfff", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Puts an API's message id in its error code parameter (bytes provided, bytes available, then the id), as an IBM i
    /// does. False when it has no room (bytes provided 0 or under 8): the API then ends in error.
    /// </summary>
    private static bool ErrorCode(Cell code, string id)
    {
        var bytes = Values.ToText(code.Get()).Select(Ebcdic.ToByte).ToArray();
        if (bytes.Length < 8) return false;
        var provided = BinaryPrimitives.ReadInt32BigEndian(bytes);
        if (provided < 8) return false;
        var available = Math.Min(provided, 15);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(4), available);
        var message = Ebcdic.Encode(id);
        for (var i = 0; i < message.Length && 8 + i < Math.Min(bytes.Length, provided); i++) bytes[8 + i] = message[i];
        code.Set(new string([.. bytes.Select(Ebcdic.ToChar)]));
        return true;
    }
}
