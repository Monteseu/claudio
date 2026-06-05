using System;
using Claudio.Json;

namespace Claudio.Automation
{
    /// <summary>
    /// A saved, optionally-triggered task. Runs a prompt through a chosen brain and (optionally)
    /// notifies/speaks when done. Triggers: "manual" (menu only), "daily" (at hour:minute on the
    /// given weekdays), or "interval" (every N minutes while Claudio is running).
    /// </summary>
    public class Recipe
    {
        public string name = "Recipe";
        public string prompt = "";
        public string brain = "gemini";       // "gemini" | "claudecode"
        public string workspace = "";          // for claudecode (empty = current/default)
        public string trigger = "manual";      // "manual" | "daily" | "interval"
        public int atHour = 9, atMinute = 0;    // for "daily"
        public int[] days = null;               // weekdays 0=Sun..6=Sat (null/empty = every day)
        public int intervalMinutes = 0;         // for "interval"
        public bool notify = true;              // macOS notification on completion
        public bool speak = false;              // speak the result
        public bool enabled = true;

        // Runtime only (not serialized): when this recipe last fired this session.
        [NonSerialized] public DateTime lastRun;

        public bool IsClaude => string.Equals(brain, "claudecode", StringComparison.OrdinalIgnoreCase);

        /// <summary>Should this recipe auto-fire now? (lastRun guards against double-firing.)</summary>
        public bool IsDue(DateTime now)
        {
            if (!enabled) return false;
            switch ((trigger ?? "manual").ToLowerInvariant())
            {
                case "interval":
                    return intervalMinutes > 0 && (now - lastRun).TotalMinutes >= intervalMinutes;
                case "daily":
                    if (days != null && days.Length > 0 && Array.IndexOf(days, (int)now.DayOfWeek) < 0) return false;
                    var sched = new DateTime(now.Year, now.Month, now.Day, atHour, atMinute, 0);
                    return now >= sched && lastRun < sched;
                default:
                    return false; // manual
            }
        }

        public static Recipe From(JNode n)
        {
            var r = new Recipe
            {
                name = n["name"].AsString("Recipe"),
                prompt = n["prompt"].AsString(""),
                brain = n["brain"].AsString("gemini"),
                workspace = n["workspace"].AsString(""),
                trigger = n["trigger"].AsString("manual"),
                atHour = n["atHour"].AsInt(9),
                atMinute = n["atMinute"].AsInt(0),
                intervalMinutes = n["intervalMinutes"].AsInt(0),
                notify = n["notify"].AsBool(true),
                speak = n["speak"].AsBool(false),
                enabled = n["enabled"].AsBool(true),
            };
            if (n["days"] is JArray da && da.Count > 0)
            {
                r.days = new int[da.Count];
                for (int i = 0; i < da.Count; i++) r.days[i] = da[i].AsInt(0);
            }
            return r;
        }

        public JObject ToJson()
        {
            var o = new JObject()
                .Set("name", name).Set("prompt", prompt).Set("brain", brain)
                .Set("workspace", workspace).Set("trigger", trigger)
                .Set("atHour", atHour).Set("atMinute", atMinute)
                .Set("intervalMinutes", intervalMinutes)
                .Set("notify", notify).Set("speak", speak).Set("enabled", enabled);
            if (days != null && days.Length > 0)
            {
                var da = new JArray();
                foreach (var d in days) da.Add((double)d);
                o.Set("days", da);
            }
            return o;
        }
    }
}
