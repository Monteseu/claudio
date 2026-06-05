using System;
using System.Collections.Generic;
using System.IO;
using Claudio.Diagnostics;
using Claudio.Json;

namespace Claudio.Automation
{
    /// <summary>Loads/saves the recipe list from recipes.json (kept next to the agent config).</summary>
    public static class RecipeStore
    {
        public static List<Recipe> Load(string path)
        {
            var list = new List<Recipe>();
            try
            {
                if (!File.Exists(path)) { WriteTemplate(path); return list; }
                string json = File.ReadAllText(path);
                if (JNode.TryParse(json, out var root) && root["recipes"] is JArray arr)
                {
                    var now = DateTime.Now;
                    for (int i = 0; i < arr.Count; i++)
                    {
                        var r = Recipe.From(arr[i]);
                        r.lastRun = now; // start "fresh" so we never catch up on missed past triggers at launch
                        list.Add(r);
                    }
                }
            }
            catch (Exception e) { ClaudioLog.Log("recipe", "load failed: " + e.Message); }
            return list;
        }

        public static void Save(string path, List<Recipe> recipes)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var arr = new JArray();
                foreach (var r in recipes) arr.Add(r.ToJson());
                File.WriteAllText(path, new JObject().Set("recipes", arr).ToJson(true));
            }
            catch (Exception e) { ClaudioLog.Log("recipe", "save failed: " + e.Message); }
        }

        private static void WriteTemplate(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var example = new Recipe
                {
                    name = "Morning briefing",
                    prompt = "Summarize my unread Slack DMs and any Notion tasks due today, then speak a short summary.",
                    brain = "gemini",
                    trigger = "manual",   // change to "daily" with atHour/atMinute/days to schedule
                    atHour = 9, atMinute = 0, days = new[] { 1, 2, 3, 4, 5 },
                    notify = true, speak = true, enabled = true,
                };
                Save(path, new List<Recipe> { example });
                ClaudioLog.Log("recipe", "wrote template: " + path);
            }
            catch (Exception e) { ClaudioLog.Log("recipe", "template write failed: " + e.Message); }
        }
    }
}
