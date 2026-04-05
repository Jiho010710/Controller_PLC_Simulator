using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ImageSimulator
{
    public static class ProfileManager
    {
        private static readonly string ProfileDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ImageSimulatorPro", "profiles");

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        static ProfileManager() => Directory.CreateDirectory(ProfileDir);

        private static string ProfilePath(string name)
            => Path.Combine(ProfileDir, $"{SanitizeName(name)}.json");

        public static void Save(string name, SimulatorConfig config)
        {
            string json = JsonSerializer.Serialize(config, JsonOpts);
            File.WriteAllText(ProfilePath(name), json);
        }

        public static SimulatorConfig? Load(string name)
        {
            string path = ProfilePath(name);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<SimulatorConfig>(File.ReadAllText(path), JsonOpts);
        }

        public static List<string> ListProfiles()
        {
            return Directory.GetFiles(ProfileDir, "*.json")
                .Select(f => Path.GetFileNameWithoutExtension(f))
                .OrderBy(n => n)
                .ToList();
        }

        public static void Delete(string name)
        {
            string path = ProfilePath(name);
            if (File.Exists(path)) File.Delete(path);
        }

        public static bool Exists(string name) => File.Exists(ProfilePath(name));

        private static string SanitizeName(string name)
            => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

        public static string ProfileDirectory => ProfileDir;
    }
}
