using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Text;

internal static class PublisherAllowlist
{
    private const string Header = "WechatArticleGuard allowlist v1";
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Snapshot Defaults = new Snapshot(new string[0]);
    internal static string[] GetPublishers()
    {
        return CurrentUser.Instance.GetPublishers();
    }

    internal static bool Contains(string publisher)
    {
        return CurrentUser.Instance.Contains(publisher);
    }

    internal static void Save(IEnumerable<string> publishers)
    {
        CurrentUser.Instance.Save(publishers);
    }

    private static class CurrentUser
    {
        internal static readonly Store Instance = new Store(CurrentUserPath());
    }

    private static string CurrentUserPath()
    {
        try {
            string directory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return directory.Length == 0 ? null : Path.Combine(directory, "WechatArticleGuard-PKU", "publisher-allowlist.txt");
        } catch (SecurityException) {
            return null;
        }
    }

    internal sealed class Store
    {
        private readonly string path;
        private readonly object writeGate = new object();
        private volatile Snapshot current;

        internal Store(string path)
        {
            this.path = path;
            Snapshot loaded;
            current = TryRead(path, out loaded) ? loaded : Defaults;
        }

        internal string[] GetPublishers()
        {
            return (string[])current.Names.Clone();
        }

        internal bool Contains(string publisher)
        {
            if (publisher == null) return false;
            try {
                return current.Lookup.Contains(Normalize(publisher));
            } catch (ArgumentException) {
                // Accessibility can supply malformed UTF-16 text.
                return false;
            }
        }

        internal void Save(IEnumerable<string> publishers)
        {
            if (path == null) throw new IOException("无法找到当前用户的本地配置目录。");
            Snapshot updated = new Snapshot(Validate(publishers));
            lock (writeGate) {
                Persist(updated);
                current = updated;
            }
        }

        private void Persist(Snapshot updated)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, Utf8)) {
                    writer.WriteLine(Header);
                    foreach (string entry in updated.Names) writer.WriteLine(entry);
                    writer.Flush();
                    stream.Flush(true);
                }

                if (File.Exists(path)) {
                    Snapshot previous;
                    string backup = TryRead(path, out previous) ? null
                        : path + ".unreadable-" + Guid.NewGuid().ToString("N") + ".bak";
                    File.Replace(temporary, path, backup);
                } else {
                    File.Move(temporary, path);
                }
            } finally {
                try {
                    File.Delete(temporary);
                } catch (IOException) {
                } catch (UnauthorizedAccessException) {
                } catch (SecurityException) {
                }
            }
        }
    }

    private static bool TryRead(string path, out Snapshot snapshot)
    {
        snapshot = null;
        if (path == null) return false;
        try {
            using (var reader = new StreamReader(path, Utf8, false)) {
                string header = reader.ReadLine();
                if (header == null || header.TrimStart('\uFEFF') != Header) return false;

                var names = new List<string>();
                string name;
                while ((name = reader.ReadLine()) != null) names.Add(name);
                snapshot = new Snapshot(Validate(names));
                return true;
            }
        } catch (IOException) {
            return false;
        } catch (UnauthorizedAccessException) {
            return false;
        } catch (SecurityException) {
            return false;
        } catch (ArgumentException) {
            return false;
        }
    }

    private static string[] Validate(IEnumerable<string> publishers)
    {
        if (publishers == null) throw new ArgumentNullException("publishers");

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string publisher in publishers) {
            if (publisher == null) continue;
            string name = Normalize(publisher);
            if (name.IndexOf('\r') >= 0 || name.IndexOf('\n') >= 0) {
                throw new ArgumentException("每行只能填写一个公众号名称。", "publishers");
            }
            if (name.Length != 0 && seen.Add(name)) names.Add(name);
        }
        return names.ToArray();
    }

    private static string Normalize(string publisher)
    {
        return publisher.Trim().Normalize(NormalizationForm.FormC);
    }

    private sealed class Snapshot
    {
        internal readonly string[] Names;
        internal readonly HashSet<string> Lookup;

        internal Snapshot(string[] names)
        {
            Names = names;
            Lookup = new HashSet<string>(names, StringComparer.Ordinal);
        }
    }
}
