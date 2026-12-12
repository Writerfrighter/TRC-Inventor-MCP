// Settings and caches in %LOCALAPPDATA%\Shaper (same files the Python version used, so
// measurements and Content Center lookups carry over).

using System;
using System.IO;
using System.Text.Json.Nodes;

namespace ShaperAddIn
{
    static class Store
    {
        public static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shaper");

        public static string PathOf(string name) => Path.Combine(Dir, name);

        public static JsonObject ReadObject(string name)
        {
            try { return JsonNode.Parse(File.ReadAllText(PathOf(name))) as JsonObject ?? new JsonObject(); }
            catch (Exception) { return new JsonObject(); }
        }

        public static void Write(string name, string json)
        {
            Directory.CreateDirectory(Dir);
            string p = PathOf(name), tmp = p + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, p, true);
        }

        public static JsonObject Obj(JsonObject parent, string key)
        {
            if (parent[key] is JsonObject o) return o;
            var made = new JsonObject();
            parent[key] = made;
            return made;
        }
    }
}
