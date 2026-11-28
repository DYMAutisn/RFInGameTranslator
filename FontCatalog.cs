using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

/// <summary>
/// Local font files only. Create and call this object exclusively on one thread (normally
/// Unity's main thread). All operations are synchronous. The plugin directory and its
/// Fonts tree must not be writable by an untrusted concurrent process: ordinary managed
/// path checks cannot close filesystem reparse-point/rename races.
/// </summary>
public sealed class FontCatalog
{
    public const long MaxFontBytes = 64L * 1024 * 1024;
    private readonly string fontsDirectory;
    private readonly string importsDirectory;
    private readonly int threadId;

    public sealed class Entry
    {
        public string Name { get; private set; }
        public string FullPath { get; private set; }
        // Non-null only for files in the catalog's reserved import namespace.
        public string ImportId { get; private set; }
        public bool IsImported { get { return ImportId != null; } }
        internal Entry(string name, string path, string id) { Name = name; FullPath = path; ImportId = id; }
    }

    /// <param name="pluginDirectory">Existing trusted plugin directory, not a DLL path.</param>
    public FontCatalog(string pluginDirectory)
    {
        if (String.IsNullOrWhiteSpace(pluginDirectory)) throw new ArgumentException("Plugin directory is required.", "pluginDirectory");
        threadId = Thread.CurrentThread.ManagedThreadId;
        string root = Path.GetFullPath(pluginDirectory);
        CheckExistingPath(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        fontsDirectory = Path.Combine(root, "Fonts");
        importsDirectory = Path.Combine(fontsDirectory, "Imported");
    }

    /// <summary>Lists valid-sized .ttf/.otf/.ttc files in Fonts and its reserved Imported subdirectory; no recursion. Missing directories yield an empty list. Unsafe entries are skipped; directory IO errors propagate.</summary>
    public IList<Entry> List()
    {
        CheckThread();
        var entries = new List<Entry>();
        CheckExistingPath(fontsDirectory);
        if (!Directory.Exists(fontsDirectory)) return entries;
        AddEntries(entries, fontsDirectory, false);
        CheckExistingPath(importsDirectory);
        if (Directory.Exists(importsDirectory)) AddEntries(entries, importsDirectory, true);
        entries.Sort(delegate(Entry a, Entry b) { return StringComparer.OrdinalIgnoreCase.Compare(a.FullPath, b.FullPath); });
        return entries.AsReadOnly();
    }

    /// <summary>Copies a chosen local font to a unique reserved name, never overwriting. Returns the new entry. Invalid data or IO errors throw; incomplete copies are removed on a best-effort basis.</summary>
    public Entry Import(string sourcePath)
    {
        CheckThread();
        if (String.IsNullOrWhiteSpace(sourcePath)) throw new ArgumentException("Source path is required.", "sourcePath");
        string source = Path.GetFullPath(sourcePath);
        string root = Path.GetPathRoot(source);
        if (String.IsNullOrEmpty(root) || root.StartsWith("\\\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType == DriveType.Network)
            throw new IOException("Source must be on a local drive.");
        string extension = Path.GetExtension(source).ToLowerInvariant();
        if (!IsFontExtension(extension)) throw new ArgumentException("Only .ttf, .otf and .ttc are accepted.", "sourcePath");
        CheckExistingPath(source);
        FileAttributes attributes = File.GetAttributes(source);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new IOException("Source must be a regular local file.");
        EnsureDirectories();
        string id = Guid.NewGuid().ToString("N");
        string target = Path.Combine(importsDirectory, id + extension);
        bool created = false;
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length <= 0 || input.Length > MaxFontBytes) throw new IOException("Font file size must be between 1 byte and 64 MiB.");
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    var buffer = new byte[65536];
                    long total = 0;
                    int count;
                    while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        total += count;
                        if (total > MaxFontBytes) throw new IOException("Font file exceeds 64 MiB.");
                        output.Write(buffer, 0, count);
                    }
                    if (total == 0) throw new IOException("Font file is empty.");
                }
            }
            return new Entry(Path.GetFileName(target), target, id + extension);
        }
        catch
        {
            if (created) { try { File.Delete(target); } catch { /* best effort */ } }
            throw;
        }
    }

    /// <summary>Deletes only an import identifier returned by this catalog, never an arbitrary path. Returns false if not present; invalid identifiers and IO failures throw.</summary>
    public bool DeleteImport(string importId)
    {
        CheckThread();
        if (!IsImportId(importId)) throw new ArgumentException("Invalid import identifier.", "importId");
        CheckExistingPath(importsDirectory);
        if (!Directory.Exists(importsDirectory)) return false;
        string path = Path.Combine(importsDirectory, importId);
        if (!File.Exists(path)) return false;
        CheckExistingPath(path);
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new IOException("Refusing to delete a non-regular file.");
        File.Delete(path);
        return true;
    }

    private void EnsureDirectories()
    {
        CheckExistingPath(fontsDirectory);
        Directory.CreateDirectory(fontsDirectory);
        CheckExistingPath(fontsDirectory);
        CheckExistingPath(importsDirectory);
        Directory.CreateDirectory(importsDirectory);
        CheckExistingPath(importsDirectory);
    }

    private static void AddEntries(List<Entry> result, string directory, bool imported)
    {
        foreach (string path in Directory.GetFiles(directory))
        {
            string name = Path.GetFileName(path);
            if (!IsFontExtension(Path.GetExtension(name)) || (imported && !IsImportId(name))) continue;
            try
            {
                FileAttributes attr = File.GetAttributes(path);
                if ((attr & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                long length = new FileInfo(path).Length;
                if (length <= 0 || length > MaxFontBytes) continue;
                result.Add(new Entry(name, path, imported ? name : null));
            }
            catch (IOException) { /* Entry disappeared or is inaccessible; skip it. */ }
            catch (UnauthorizedAccessException) { /* Skip inaccessible entry. */ }
        }
    }

    private static bool IsFontExtension(string ext)
    {
        return String.Equals(ext, ".ttf", StringComparison.OrdinalIgnoreCase) || String.Equals(ext, ".otf", StringComparison.OrdinalIgnoreCase) || String.Equals(ext, ".ttc", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsImportId(string value)
    {
        if (String.IsNullOrEmpty(value) || value.Length < 36 || value.Length > 37) return false;
        string ext = value.Substring(32);
        Guid parsed;
        return IsFontExtension(ext) && Guid.TryParseExact(value.Substring(0, 32), "N", out parsed);
    }

    // Inspect every existing component, including ancestors, to reject junctions and symlinks.
    private static void CheckExistingPath(string path)
    {
        string current = Path.GetFullPath(path);
        while (!String.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse points are not allowed: " + current);
            }
            string parent = Path.GetDirectoryName(current);
            if (String.IsNullOrEmpty(parent) || String.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
            current = parent;
        }
    }

    private void CheckThread()
    {
        if (Thread.CurrentThread.ManagedThreadId != threadId) throw new InvalidOperationException("FontCatalog must be called from its creating thread.");
    }
}
