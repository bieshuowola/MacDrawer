using System.IO;
using System.Text.Json;

namespace MacDrawer;

// Strictly read-only importer for existing MacDock drawer preferences and ordering.
// Never creates, modifies, renames, or deletes any file in the MacDock directory.
internal static class LegacyMigrator
{
    const long MaxSourceBytes = 8L * 1024 * 1024;

    sealed class LegacyEntry
    {
        public string? Id { get; set; }
        public string? Path { get; set; }
        public string? Name { get; set; }
        public string? Origin { get; set; }
        public string? Source { get; set; }
        public bool? AutoName { get; set; }
        public string? ShellVerb { get; set; }
    }

    sealed class LegacyConfig
    {
        public int Version { get; set; }
        public string? Monitor { get; set; }
        public string? Mode { get; set; }
        public bool ReducedMotion { get; set; }
        public bool ListView { get; set; }
        public string? Appearance { get; set; }
        public bool? AutoCheckUpdates { get; set; }
        public bool DoubleClickToOpen { get; set; }
        public int DrawerRows { get; set; }
        public int DrawerColumns { get; set; }
        public List<LegacyEntry>? Entries { get; set; }
    }

    internal static Config? TryImportReadOnly(string targetRoot, string? legacyRootOverride = null)
    {
        try
        {
            string sourceRoot = legacyRootOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDock");
            string sourceFile = Path.Combine(sourceRoot, "config.json");
            if (!File.Exists(sourceFile)) return null;

            // Verify physical path isolation so junction/symlink/MSIX aliasing never overlaps source and target.
            string physicalTarget = ProfileLocation.PhysicalDirectory(targetRoot);
            string physicalSource = ProfileLocation.PhysicalDirectory(sourceRoot);
            if (string.Equals(physicalTarget, physicalSource, StringComparison.OrdinalIgnoreCase))
                return null;

            byte[] raw;
            using (var stream = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length <= 0 || stream.Length > MaxSourceBytes) return null;
                raw = new byte[stream.Length];
                int read = 0;
                while (read < raw.Length)
                {
                    int n = stream.Read(raw, read, raw.Length - read);
                    if (n == 0) break;
                    read += n;
                }
                if (read != raw.Length) return null;
            }

            var legacy = JsonSerializer.Deserialize<LegacyConfig>(raw);
            if (legacy == null || legacy.Version is not (1 or 2 or 3) || legacy.Entries == null)
                return null;

            var result = new Config
            {
                Version = 1,
                Monitor = legacy.Monitor ?? "",
                Mode = legacy.Mode is "自定义" or "按类型" or "首字母" ? legacy.Mode : "自定义",
                ReducedMotion = legacy.ReducedMotion,
                ListView = legacy.ListView,
                Appearance = legacy.Appearance is "system" or "light" or "dark" ? legacy.Appearance : "system",
                AutoCheckUpdates = legacy.AutoCheckUpdates ?? true,
                DoubleClickToOpen = legacy.DoubleClickToOpen,
                DrawerRows = Math.Clamp(legacy.DrawerRows, 0, 8),
                DrawerColumns = Math.Clamp(legacy.DrawerColumns, 0, 12),
                ImportedFromMacDock = true
            };

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in legacy.Entries)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Path) || item.Name == null) continue;
                string src = item.Source ?? "";

                // Respect v1/v2 historical semantic: old 'manual' included auto-imported Start Menu items.
                // Only import confirmed manual entries from v3; for v1/v2 keep real desktop/system items only.
                string mappedSource;
                if (src == "desktop" && Desktop.IsDesktopPath(item.Path))
                    mappedSource = "desktop";
                else if (src == "system" && item.Path.StartsWith("::", StringComparison.Ordinal))
                    mappedSource = "system";
                else if (legacy.Version >= 3 && src == "manual")
                    mappedSource = "manual";
                else
                    continue;

                if (!seenPaths.Add(item.Path)) continue;
                string id = !string.IsNullOrWhiteSpace(item.Id) && seenIds.Add(item.Id)
                    ? item.Id
                    : Guid.NewGuid().ToString("N");
                seenIds.Add(id);

                result.Entries.Add(new Entry
                {
                    Id = id,
                    Path = item.Path,
                    Name = item.Name,
                    Origin = mappedSource == "manual" ? (item.Origin ?? "migrated-from-macdock") : "desktop",
                    Source = mappedSource,
                    AutoName = item.AutoName ?? true,
                    ShellVerb = mappedSource == "system" ? item.ShellVerb : null
                });
            }

            return result;
        }
        catch (Exception e)
        {
            DiagnosticsLog.Error(e, "migration.macdock");
            return null;
        }
    }
}
