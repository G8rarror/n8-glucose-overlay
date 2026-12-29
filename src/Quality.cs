using System;
using System.Collections.Generic;
using System.Globalization;

namespace N8
{
    /// <summary>
    /// Sensor-quality checks from the CGM readings alone. A flag pauses the estimate text and says why; it never hides the reading
    /// and never changes the low or high notices. Only patterns that real history showed to make the estimate unreliable are flagged:
    /// readings outside the sensor's 40-400 range, a sudden step (calibration or sensor error), and the first readings after a gap
    /// (new sensor warm-up or signal loss). A compression-low check was tried and left out: on 90 days of history its pattern
    /// (steady, sharp drop, rebound) matched daytime lows that were real and treated, so it would have called real lows false.
    /// </summary>
    public static class SensorQuality
    {
        public const int SensorMin = 40, SensorMax = 400;
        /// <summary>Readings to look back over (newest first): a count, not a time, so the reading before a long gap is still seen.</summary>
        public const int ReadingsNeeded = 12;

        public sealed class Options
        {
            /// <summary>A change between neighbouring readings (at most 7.5 minutes apart) of at least this many mg/dL is a sudden step.</summary>
            public int JumpMgdl = 40;
            /// <summary>A gap of at least this many minutes between readings counts as a break (G7 warm-up is 30 minutes).</summary>
            public double GapMinutes = 25;
            /// <summary>How long a step or a break pauses the estimate: until it has left the 30-minute trend window.</summary>
            public double HoldMinutes = 30;
            public Options Copy() { return (Options)MemberwiseClone(); }
        }
        public static readonly Options Default = new Options();

        public enum Kind { None, AboveRange, BelowRange, Jump, Resumed }

        public sealed class Result
        {
            public Kind Kind;
            /// <summary>Size of the step (signed mg/dL) or of the gap (minutes).</summary>
            public int Size;
            public bool Flagged { get { return Kind != Kind.None; } }
            /// <summary>Short text for the estimate line, such as "est. paused · sudden +58 step".</summary>
            public string Text(bool mmol)
            {
                Func<int, string> f = x => mmol ? (x / 18.0182).ToString("0.0", CultureInfo.InvariantCulture) : x.ToString(CultureInfo.InvariantCulture);
                switch (Kind)
                {
                    case Kind.AboveRange: return "est. paused · above sensor range";
                    case Kind.BelowRange: return "est. paused · below sensor range";
                    case Kind.Jump: return "est. paused · sudden " + (Size > 0 ? "+" : "−") + f(Math.Abs(Size)) + " step";
                    case Kind.Resumed: return "est. paused · readings resumed after " + Size + "m gap";
                    default: return null;
                }
            }
            /// <summary>Name for metrics and logs.</summary>
            public string Code
            {
                get
                {
                    switch (Kind)
                    {
                        case Kind.AboveRange: return "above_range";
                        case Kind.BelowRange: return "below_range";
                        case Kind.Jump: return "jump";
                        case Kind.Resumed: return "resumed";
                        default: return "ok";
                    }
                }
            }
        }

        /// <summary>Checks the newest reading against those before it (newest first, deduplicated, any count).</summary>
        public static Result Assess(IList<Reading> newestFirst, Options o = null)
        {
            o = o ?? Default;
            var result = new Result();
            if (newestFirst == null || newestFirst.Count == 0) return result;
            var newest = newestFirst[0];
            if (newest.Mgdl > SensorMax) { result.Kind = Kind.AboveRange; return result; }
            if (newest.Mgdl < SensorMin) { result.Kind = Kind.BelowRange; return result; }
            for (int i = 1; i < newestFirst.Count; i++)
            {
                Reading later = newestFirst[i - 1], earlier = newestFirst[i];
                // Only pairs whose later reading is still inside the hold window matter.
                if ((newest.Time - later.Time).TotalMinutes > o.HoldMinutes) break;
                double gap = (later.Time - earlier.Time).TotalMinutes;
                if (gap >= o.GapMinutes) { result.Kind = Kind.Resumed; result.Size = (int)Math.Round(gap); return result; }
                int step = later.Mgdl - earlier.Mgdl;
                if (gap <= 7.5 && Math.Abs(step) >= o.JumpMgdl && earlier.Mgdl >= SensorMin && earlier.Mgdl <= SensorMax && later.Mgdl <= SensorMax)
                { result.Kind = Kind.Jump; result.Size = step; return result; }
            }
            return result;
        }
    }
}
