using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MacDrawer;

public sealed class Entry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string Origin { get; set; } = "";
    // desktop: mirrored from real desktop item; system: shell namespace desktop icon;
    // manual: added explicitly by the user and never touched by desktop sync.
    public string Source { get; set; } = "desktop";
    public bool AutoName { get; set; } = true;
    public string? ShellVerb { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FolderId { get; set; }

    [JsonIgnore] public bool IsVirtual => Path.StartsWith("::", StringComparison.Ordinal);
    [JsonIgnore] public bool IsAppFolder => Source == "folder";
    [JsonIgnore] public bool InDrawer => Source is "desktop" or "system" or "manual" or "folder";
    [JsonIgnore] public bool IsTopLevelInDrawer => InDrawer && string.IsNullOrEmpty(FolderId);
    [JsonIgnore] public bool IsAlias => Source is "manual" or "legacy" or "retired-auto";
    [JsonIgnore] public string Target => (IsVirtual || IsAppFolder) ? "" : Shell.Resolve(Path);
    [JsonIgnore] public string Category => IsAppFolder ? "应用文件夹" : (IsVirtual ? "系统" : Classify(Target));

    public static string Classify(string path)
    {
        if (Directory.Exists(path)) return "文件夹";
        return System.IO.Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".exe" or ".lnk" or ".appref-ms" or ".url" => "应用程序",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".heic" => "图片",
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" => "压缩文件",
            ".mp4" or ".mov" or ".mkv" or ".mp3" or ".wav" or ".flac" => "影音",
            _ => "文档"
        };
    }
}

public sealed class DrawerFolder
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新文件夹";
    public List<string> ItemIds { get; set; } = new();
}

public sealed class Config
{
    public int Version { get; set; } = 1;
    public string Monitor { get; set; } = "";
    public string Mode { get; set; } = "自定义";
    public bool ReducedMotion { get; set; }
    public bool ListView { get; set; }
    public string Appearance { get; set; } = "system";
    public bool AutoCheckUpdates { get; set; } = true;
    public bool DoubleClickToOpen { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? ToggleShortcutKeys { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? PinShortcutKeys { get; set; }
    public int DrawerRows { get; set; }
    public int DrawerColumns { get; set; }
    public int DrawerIconSizeDip { get; set; }
    public bool ImportedFromMacDock { get; set; }
    public bool FirstRunPinHintShown { get; set; }
    public List<Entry> Entries { get; set; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DrawerFolder>? Folders { get; set; }
}

public sealed class Store
{
    public string FilePath { get; }
    public Config Data { get; private set; } = new();
    public string? Warning { get; private set; }
    internal bool IsFirstRun { get; private set; }
    string persistedOrder = "";
    readonly bool userProfile;

    public Store(string? root = null, string? legacyMacDockRoot = null)
    {
        userProfile = root == null;
        root ??= System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDrawer");
        Directory.CreateDirectory(root);
        if (userProfile) ProfileLocation.RequireUserProfile(root);
        FilePath = System.IO.Path.Combine(root, "config.json");
        var history = System.IO.Path.Combine(root, "arrangements");
        IEnumerable<string> Revisions() => Directory.Exists(history)
            ? Directory.EnumerateFiles(history, "*.json").OrderByDescending(File.GetLastWriteTimeUtc)
            : Array.Empty<string>();

        bool primaryExists = File.Exists(FilePath);
        if (primaryExists)
        {
            try { Data = Read(FilePath); }
            catch (Exception e) when (e is JsonException or InvalidDataException)
            {
                File.Copy(FilePath, FilePath + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffff") + "-" + Guid.NewGuid().ToString("N"));
                Recover(Revisions());
            }
        }
        else if (File.Exists(FilePath + ".bak") || File.Exists(FilePath + ".tmp") || Revisions().Any() ||
            Directory.EnumerateFiles(root, "config.json.*").Any())
        {
            Recover(Revisions());
        }
        else
        {
            IsFirstRun = true;
            var imported = LegacyMigrator.TryImportReadOnly(root, legacyMacDockRoot);
            if (imported != null)
            {
                Data = imported;
                Data.ImportedFromMacDock = true;
            }
        }
        persistedOrder = OrderSignature();
    }

    void Recover(IEnumerable<string> revisions)
    {
        var candidates = new[] { FilePath + ".tmp", FilePath + ".bak" }.Concat(revisions)
            .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc);
        foreach (var candidate in candidates)
        {
            try { Data = Read(candidate); Warning = "主配置不可用，已从有效备份恢复。"; return; }
            catch (Exception error) when (error is JsonException or InvalidDataException or FileNotFoundException) { }
        }
        throw new InvalidDataException("检测到历史配置，但未找到可读备份。现有文件已保留，请从安全备份恢复后再启动。");
    }

    string OrderSignature() => JsonSerializer.Serialize(new { EntryIds = Data.Entries.Select(e => e.Id), Data.Folders });

    static Config Read(string p)
    {
        var c = JsonSerializer.Deserialize<Config>(File.ReadAllText(p)) ?? throw new InvalidDataException();
        if (c.Version != 1 || c.Entries == null || c.Entries.Any(e => e == null || string.IsNullOrWhiteSpace(e.Path) || string.IsNullOrWhiteSpace(e.Id) || e.Name == null))
            throw new InvalidDataException("Invalid configuration");
        if (c.Entries.Select(e => e.Id).Distinct().Count() != c.Entries.Count) throw new InvalidDataException();
        if (!new[] { "自定义", "按类型", "首字母" }.Contains(c.Mode)) c.Mode = "自定义";
        if (!new[] { "system", "light", "dark" }.Contains(c.Appearance)) c.Appearance = "system";

        var toggle = ShortcutBinding.Create(c.ToggleShortcutKeys);
        var pin = ShortcutBinding.Create(c.PinShortcutKeys);
        if (toggle != null && pin != null && toggle.ConflictsWith(pin))
            pin = null;
        c.ToggleShortcutKeys = toggle?.ToArray();
        c.PinShortcutKeys = pin?.ToArray();
        c.DrawerRows = Math.Clamp(c.DrawerRows, 0, 8);
        c.DrawerColumns = Math.Clamp(c.DrawerColumns, 0, 12);
        c.DrawerIconSizeDip = Layout.NormalizeIconSizeDip(c.DrawerIconSizeDip);
        ReconcileFolders(c);
        return c;
    }

    public DrawerFolder? GetFolder(string folderId) => Data.Folders?.Find(f => f.Id == folderId);

    public Entry? GetFolderEntry(string folderId) => Data.Entries.Find(e => e.IsAppFolder && e.Id == folderId);

    public IReadOnlyList<Entry> GetFolderItems(string folderId)
    {
        var folder = GetFolder(folderId);
        if (folder == null) return Array.Empty<Entry>();
        var members = Data.Entries.Where(e => IsFolderItem(e) && e.FolderId == folderId).ToDictionary(e => e.Id);
        return folder.ItemIds.Select(id => members.GetValueOrDefault(id)).OfType<Entry>().ToArray();
    }

    static bool IsFolderItem(Entry entry) => entry.InDrawer && !entry.IsAppFolder;

    static Entry FolderEntry(DrawerFolder folder) => new()
    {
        Source = "folder",
        Path = "folder://" + folder.Id,
        Id = folder.Id,
        Name = folder.Name,
        AutoName = false
    };

    public DrawerFolder? CreateFolder(string draggedEntryId, string targetEntryId, string? name = null)
    {
        if (draggedEntryId == targetEntryId) return null;
        var dragged = Data.Entries.Find(e => e.Id == draggedEntryId && IsFolderItem(e));
        var target = Data.Entries.Find(e => e.Id == targetEntryId && IsFolderItem(e));
        if (dragged == null || target == null) return null;

        var folder = new DrawerFolder
        {
            Name = string.IsNullOrWhiteSpace(name) ? "新文件夹" : NormalizeFolderName(name),
            ItemIds = new() { target.Id, dragged.Id }
        };
        Data.Entries.Insert(Data.Entries.IndexOf(target), FolderEntry(folder));
        (Data.Folders ??= new()).Add(folder);
        dragged.FolderId = target.FolderId = folder.Id;
        ReconcileFolders();
        return folder;
    }

    public bool AddToFolder(string folderId, IReadOnlyList<string> entryIds, int? insertIndex = null)
    {
        var folder = GetFolder(folderId);
        if (folder == null) return false;
        var byId = Data.Entries.Where(IsFolderItem).ToDictionary(e => e.Id);
        var items = entryIds.Distinct().Select(id => byId.GetValueOrDefault(id)).OfType<Entry>()
            .Where(e => insertIndex.HasValue || e.FolderId != folderId).ToArray();
        if (items.Length == 0) return false;

        foreach (var item in items)
        {
            folder.ItemIds.Remove(item.Id);
            item.FolderId = folderId;
        }
        var index = Math.Clamp(insertIndex ?? folder.ItemIds.Count, 0, folder.ItemIds.Count);
        folder.ItemIds.InsertRange(index, items.Select(e => e.Id));
        ReconcileFolders();
        return true;
    }

    public bool MoveOutOfFolder(string folderId, string entryId, int? rootInsertIndex = null)
    {
        var folder = GetFolder(folderId);
        var cover = GetFolderEntry(folderId);
        var item = Data.Entries.Find(e => e.Id == entryId && e.FolderId == folderId && IsFolderItem(e));
        if (folder == null || cover == null || item == null || !folder.ItemIds.Remove(entryId)) return false;

        var entries = Data.Entries;
        entries.Remove(item);
        item.FolderId = null;
        var nextRoot = rootInsertIndex.HasValue
            ? entries.Where(e => e.IsTopLevelInDrawer).Skip(Math.Max(0, rootInsertIndex.Value)).FirstOrDefault()
            : null;
        var index = rootInsertIndex.HasValue
            ? (nextRoot == null ? entries.Count : entries.IndexOf(nextRoot))
            : entries.IndexOf(cover) + 1;
        entries.Insert(index, item);
        ReconcileFolders();
        return true;
    }

    public bool ReorderFolderItem(string folderId, string entryId, int targetIndex)
    {
        var ids = GetFolder(folderId)?.ItemIds;
        if (ids == null) return false;
        var oldIndex = ids.IndexOf(entryId);
        var index = Math.Clamp(targetIndex, 0, Math.Max(0, ids.Count - 1));
        if (oldIndex < 0 || oldIndex == index) return false;
        ids.RemoveAt(oldIndex);
        ids.Insert(index, entryId);
        return true;
    }

    static string NormalizeFolderName(string name)
    {
        name = name.Trim();
        if (name.Length <= 64) return name;
        return name[..(char.IsHighSurrogate(name[63]) ? 63 : 64)].TrimEnd();
    }

    public bool RenameFolder(string folderId, string newName)
    {
        var folder = GetFolder(folderId);
        var cover = GetFolderEntry(folderId);
        if (folder == null || cover == null || string.IsNullOrWhiteSpace(newName)) return false;
        var name = NormalizeFolderName(newName);
        if (folder.Name == name && cover.Name == name) return false;
        folder.Name = cover.Name = name;
        return true;
    }

    public bool DissolveFolder(string folderId)
    {
        var folder = GetFolder(folderId);
        if (folder == null) return false;
        ReleaseFolder(Data.Entries, GetFolderEntry(folderId), GetFolderItems(folderId));
        Data.Folders!.Remove(folder);
        ReconcileFolders();
        return true;
    }

    static void ReleaseFolder(List<Entry> entries, Entry? cover, IReadOnlyList<Entry> items)
    {
        foreach (var item in items)
        {
            item.FolderId = null;
            if (cover != null) entries.Remove(item);
        }
        if (cover == null) return;
        var index = entries.IndexOf(cover);
        entries.RemoveAt(index);
        entries.InsertRange(index, items);
    }

    public bool ReconcileFolders() => ReconcileFolders(Data);

    static bool ReconcileFolders(Config data)
    {
        var entries = data.Entries;
        var byId = entries.ToDictionary(e => e.Id);
        var folderIds = new HashSet<string>();
        var memberIds = new HashSet<string>();
        bool changed = false;

        if (data.Folders is { } folders)
        {
            changed = folders.RemoveAll(f => f == null || string.IsNullOrWhiteSpace(f.Id) ||
                (byId.TryGetValue(f.Id, out var entry) && !entry.IsAppFolder) || !folderIds.Add(f.Id)) > 0;
            foreach (var folder in folders.ToArray())
            {
                var seen = new HashSet<string>();
                var items = (folder.ItemIds ?? new()).Where(id => id != null && byId.TryGetValue(id, out var entry) &&
                    IsFolderItem(entry) && entry.FolderId == folder.Id && seen.Add(id)).Select(id => byId[id]).ToArray();
                var cover = byId.GetValueOrDefault(folder.Id);
                if (items.Length < 2)
                {
                    ReleaseFolder(entries, cover, items);
                    folders.Remove(folder);
                    folderIds.Remove(folder.Id);
                    changed = true;
                    continue;
                }

                memberIds.UnionWith(seen);
                if (items.Length != folder.ItemIds?.Count)
                {
                    folder.ItemIds = items.Select(e => e.Id).ToList();
                    changed = true;
                }
                var name = string.IsNullOrWhiteSpace(folder.Name) ? "新文件夹" : NormalizeFolderName(folder.Name);
                if (cover == null)
                {
                    folder.Name = name;
                    entries.Insert(entries.IndexOf(items[0]), FolderEntry(folder));
                    changed = true;
                }
                else if (cover.Name != name || folder.Name != name || cover.AutoName || cover.Path != "folder://" + folder.Id)
                {
                    cover.Name = folder.Name = name;
                    cover.AutoName = false;
                    cover.Path = "folder://" + folder.Id;
                    changed = true;
                }
            }
            if (folders.Count == 0)
            {
                data.Folders = null;
                changed = true;
            }
        }

        changed |= entries.RemoveAll(e => e.IsAppFolder && !folderIds.Contains(e.Id)) > 0;
        foreach (var entry in entries)
        {
            if (entry.FolderId == null || memberIds.Contains(entry.Id)) continue;
            entry.FolderId = null;
            changed = true;
        }
        return changed;
    }

    public bool Add(string path, string? name = null, string source = "manual", string? folderId = null)
    {
        path = System.IO.Path.GetFullPath(path);
        if (!File.Exists(path) && !Directory.Exists(path)) return false;
        var old = Data.Entries.FirstOrDefault(e => !e.IsAppFolder && string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));
        if (old != null)
        {
            if (old.Source is "legacy" or "retired-auto") { old.Source = "manual"; old.Origin = "user-added"; }
            return folderId != null && AddToFolder(folderId, new[] { old.Id });
        }
        var entry = new Entry
        {
            Path = path,
            Source = source,
            Origin = source == "manual" ? "user-added" : "desktop",
            Name = name ?? (Directory.Exists(path) ? new DirectoryInfo(path).Name : System.IO.Path.GetFileNameWithoutExtension(path))
        };
        Data.Entries.Add(entry);
        if (folderId != null) AddToFolder(folderId, new[] { entry.Id });
        return true;
    }

    public void Save() => SaveCore(false);

    internal void SaveSettings()
    {
        try { SaveCore(true); }
        finally { try { File.Delete(FilePath + ".settings-tmp"); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    void SaveCore(bool settings)
    {
        if (userProfile) ProfileLocation.RequireUserProfile(System.IO.Path.GetDirectoryName(FilePath)!);
        if (Data.Entries.Select(e => e.Id).Distinct().Count() != Data.Entries.Count)
            throw new InvalidDataException("图标 ID 重复，已保留上一次有效布局。");
        var order = OrderSignature();
        var tmp = FilePath + (settings ? ".settings-tmp" : ".tmp");
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(f, Data, new JsonSerializerOptions { WriteIndented = true });
            f.Flush(true);
        }
        if (File.Exists(FilePath))
        {
            try { Read(FilePath); File.Copy(FilePath, FilePath + ".bak", true); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { }
        }
        var expected = File.ReadAllBytes(tmp);
        if (!Native.MoveFileEx(tmp, FilePath, 0x9))
        {
            var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            throw new System.ComponentModel.Win32Exception(error);
        }
        if (!File.ReadAllBytes(FilePath).AsSpan().SequenceEqual(expected))
            throw new IOException("配置写入校验失败，当前排列尚未确认保存。原有备份已保留。");
        if (userProfile) ProfileLocation.RequireUserProfile(System.IO.Path.GetDirectoryName(FilePath)!);
        if (!settings && order != persistedOrder)
        {
            try
            {
                var history = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(FilePath)!, "arrangements");
                Directory.CreateDirectory(history);
                File.WriteAllBytes(System.IO.Path.Combine(history, DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffff") + "-" + Guid.NewGuid().ToString("N") + ".json"), expected);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Warning = "配置已保存，但历史布局副本未能写入：" + e.Message;
            }
        }
        if (!settings) persistedOrder = order;
        IsFirstRun = false;
    }

    public bool SortScope(IReadOnlyList<string> scope, string source, int index)
    {
        // Validate the whole permutation before touching any slot. A stale drag may
        // reference a dissolved folder or repeat a tile during a view refresh.
        var ids = scope.ToHashSet();
        if (ids.Count != scope.Count || !ids.Contains(source)) return false;
        var slots = Enumerable.Range(0, Data.Entries.Count).Where(i => ids.Contains(Data.Entries[i].Id)).ToArray();
        if (slots.Length != scope.Count || !slots.Select(i => Data.Entries[i].Id).SequenceEqual(scope)) return false;
        var order = slots.Select(i => Data.Entries[i]).ToList();
        int from = order.FindIndex(e => e.Id == source);
        var item = order[from];
        order.RemoveAt(from);
        order.Insert(Math.Clamp(index, 0, order.Count), item);
        for (int i = 0; i < slots.Length; i++) Data.Entries[slots[i]] = order[i];
        return true;
    }

    // Reconcile only mirrored (desktop/system) entries. Manual entries and user ordering are untouched.
    public bool Sync(IReadOnlyList<DesktopItem> items, IReadOnlySet<string>? readableFolders = null)
    {
        var changed = false;
        for (var i = Data.Entries.Count - 1; i >= 0; i--)
        {
            var e = Data.Entries[i];
            if (e.Source is not ("desktop" or "system")) continue;
            if (e.Source == "desktop" && readableFolders != null && !readableFolders.Contains(System.IO.Path.GetDirectoryName(e.Path) ?? "")) continue;
            if (items.Any(x => string.Equals(x.Path, e.Path, StringComparison.OrdinalIgnoreCase))) continue;
            if (e.Source == "system") { e.Source = "retired-auto"; e.Origin = "桌面视图中已隐藏的系统图标"; }
            else Data.Entries.RemoveAt(i);
            changed = true;
        }
        foreach (var item in items)
        {
            var e = Data.Entries.FirstOrDefault(x => !x.IsAppFolder && string.Equals(x.Path, item.Path, StringComparison.OrdinalIgnoreCase));
            if (e == null)
            {
                Data.Entries.Add(new Entry { Path = item.Path, Name = item.Name, Source = item.Source, ShellVerb = item.Shell });
                changed = true;
                continue;
            }
            if (e.Source != item.Source) { e.Source = item.Source; changed = true; }
            if (e.ShellVerb != item.Shell) { e.ShellVerb = item.Shell; changed = true; }
            if (e.AutoName && e.Name != item.Name) { e.Name = item.Name; changed = true; }
        }
        return ReconcileFolders() || changed;
    }

    internal void Initialize(IReadOnlyList<DesktopItem> items, IReadOnlyList<DesktopView.PositionedItem> positions, int columns = 1, int rows = 1)
    {
        if (!IsFirstRun) return;
        if (Data.Entries.Count > 0)
        {
            // Migrated from MacDock: reconcile against live desktop while preserving imported relative order.
            Sync(items, Desktop.ReadableFolders);
            Save();
            return;
        }
        var byPath = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items) byPath.TryAdd(item.Path, item);
        var ordered = new List<DesktopItem>();
        foreach (var position in positions)
            if (byPath.Remove(position.Path, out var item)) ordered.Add(item);
        foreach (var item in items)
            if (byPath.Remove(item.Path)) ordered.Add(item);
        foreach (var page in ordered.Chunk(Math.Max(1, columns * rows)))
        {
            var visual = new DesktopItem[page.Length];
            int next = 0;
            foreach (int slot in Enumerable.Range(0, page.Length).OrderBy(slot => slot % Math.Max(1, columns)))
                visual[slot] = page[next++];
            foreach (var item in visual)
                Data.Entries.Add(new Entry { Path = item.Path, Name = item.Name, Source = item.Source, ShellVerb = item.Shell });
        }
        Save();
    }

    public bool Repoint(string oldPath, string newPath, bool maintainDesktopBoundary = false)
    {
        var e = Data.Entries.FirstOrDefault(x => !x.IsAppFolder && string.Equals(x.Path, oldPath, StringComparison.OrdinalIgnoreCase));
        if (e == null) return false;
        if (maintainDesktopBoundary && e.Source == "desktop" && !Desktop.IsDesktopPath(newPath))
        {
            Data.Entries.Remove(e);
            ReconcileFolders();
            return true;
        }
        e.Path = newPath;
        if (e.AutoName) e.Name = Desktop.DisplayName(newPath);
        ReconcileFolders();
        return true;
    }
}

public static class Alphabet
{
    static readonly int[] Limits = { -20319, -20284, -19776, -19219, -18711, -18527, -18240, -17923, -17418, -16475, -16213, -15641, -15166, -14923, -14915, -14631, -14150, -14091, -13319, -12839, -12557, -11848, -11056, -10247 };
    const string Letters = "ABCDEFGHJKLMNOPQRSTWXYZ";
    static Alphabet() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static string Initial(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "#";
        var c = s.Trim()[0];
        if (char.IsAsciiLetter(c)) return char.ToUpperInvariant(c).ToString();
        if (c < 0x4e00 || c > 0x9fff) return "#";
        var b = Encoding.GetEncoding(936, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback).GetBytes(c.ToString());
        if (b.Length != 2) return "#";
        int code = b[0] * 256 + b[1] - 65536;
        if (code > -10247) return "#";
        for (var i = Limits.Length - 2; i >= 0; i--) if (code >= Limits[i]) return Letters[i].ToString();
        return "#";
    }

    public static IEnumerable<IGrouping<string, Entry>> Groups(IEnumerable<Entry> entries, string mode)
    {
        if (mode == "自定义") return entries.GroupBy(_ => "");
        var compare = StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), true);
        return entries.OrderBy(e => e.Name, compare).GroupBy(e => mode == "按类型" ? e.Category : Initial(e.Name)).OrderBy(g => g.Key, compare);
    }
}
