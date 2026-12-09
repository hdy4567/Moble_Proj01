using System.Globalization;
using System.Text.RegularExpressions;

namespace Moble_Proj01.Services
{
    public enum FlightCommandKind { None, Takeoff, Land, Rtl, Hold, Goto }

    /// <summary>
    /// Chat text -> flight command for ArduPilot (Korean or English):
    ///   "이륙 40m" / "takeoff 40"        -> Takeoff (number = altitude m, default by caller)
    ///   "착륙" / "land"                  -> Land
    ///   "귀환" / "복귀" / "rtl"           -> Rtl
    ///   "정지" / "호버" / "hold" / "stop" -> Hold
    ///   "이동 서울" / "goto 37.56 126.97 [alt]" -> Goto (target from a city name or "lat lng", number = altitude)
    /// Anything else returns None and goes to the chatbot as before.
    /// </summary>
    public static class FlightCommandParser
    {
        public static readonly (string Name, double Lat, double Lng)[] Cities =
        {
            ("부산", 35.1796, 129.0756),
            ("제주", 33.4996, 126.5312),
            ("대구", 35.8714, 128.6014),
            ("대전", 36.3504, 127.3845),
            ("광주", 35.1595, 126.8526),
            ("인천", 37.4563, 126.7052),
            ("서울", 37.5665, 126.9780),
        };

        private static readonly Regex Number = new(@"-?\d+(?:\.\d+)?", RegexOptions.Compiled);

        public static FlightCommandKind Parse(string query, out double? number, out (double Lat, double Lng)? target)
        {
            number = null;
            target = null;
            string q = query.Trim();
            string lower = q.ToLowerInvariant();

            if (Has(lower, "이륙") || Word(lower, "takeoff") || lower.Contains("take off"))
            {
                number = FirstNumber(q);
                return FlightCommandKind.Takeoff;
            }
            if (Has(lower, "착륙") || Word(lower, "land")) return FlightCommandKind.Land;
            if (Has(lower, "귀환") || Has(lower, "복귀") || Word(lower, "rtl")) return FlightCommandKind.Rtl;
            if (Has(lower, "정지") || Has(lower, "호버") || Has(lower, "멈춰") || Word(lower, "hold") || Word(lower, "hover") || Word(lower, "stop"))
                return FlightCommandKind.Hold;

            if (Has(lower, "이동") || Word(lower, "goto") || lower.Contains("go to") || lower.Contains("fly to"))
            {
                foreach (var c in Cities)
                {
                    if (q.Contains(c.Name)) { target = (c.Lat, c.Lng); number = FirstNumber(q); return FlightCommandKind.Goto; }
                }
                var m = Number.Matches(q);
                if (m.Count >= 2 && TryNum(m[0].Value, out double lat) && TryNum(m[1].Value, out double lng)
                    && System.Math.Abs(lat) <= 90 && System.Math.Abs(lng) <= 180)
                {
                    target = (lat, lng);
                    if (m.Count >= 3 && TryNum(m[2].Value, out double alt)) number = alt;
                }
                return FlightCommandKind.Goto; // target may be null: caller explains the format
            }
            return FlightCommandKind.None;
        }

        private static bool Has(string s, string token) => s.Contains(token);
        private static bool Word(string s, string w) => Regex.IsMatch(s, $@"\b{Regex.Escape(w)}\b");
        private static bool TryNum(string s, out double v) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);

        private static double? FirstNumber(string q)
        {
            var m = Number.Match(q);
            return m.Success && TryNum(m.Value, out double v) ? v : null;
        }
    }
}
