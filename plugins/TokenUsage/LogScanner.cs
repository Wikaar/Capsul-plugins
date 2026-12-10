using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace TokenUsagePlugin;

/// <summary>
/// Читает журналы Claude Code и Codex на этом компьютере и складывает токены в <see cref="UsageLedger"/>.
/// Файлы дописываются в конец, поэтому помним, до какого места каждый уже прочитан, и в следующий раз читаем только новое.
/// Смотрим файлы, менявшиеся за последние 40 дней. Плагин только читает — ничего в этих папках не меняет.
/// </summary>
internal sealed class LogScanner
{
    public const string Claude = "claude";
    public const string Codex = "codex";
    /// <summary>Мозг ChatGPT в Доке — Codex в своей папке (%AppData%\CapsulDock\Capsul\codex-home).</summary>
    public const string Capsul = "capsul";

    private sealed class FileMark
    {
        public long Offset;
        public long Length;
        public DateTime Written;
        public CodexFileState? Codex;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, FileMark> _marks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenClaude = new();
    public UsageLedger Ledger { get; } = new();

    /// <summary>Какие источники вообще нашлись на компьютере (для подсказок в виджете).</summary>
    private readonly HashSet<string> _found = new();

    public bool Has(string source)
    {
        lock (_gate) return _found.Contains(source);
    }

    public DateTime LastScan { get; private set; }

    /// <summary>Прочитать счёт, пока сканер его не меняет (сканирование идёт в фоне).</summary>
    public T Read<T>(Func<UsageLedger, T> read)
    {
        lock (_gate) return read(Ledger);
    }

    /// <summary>Пройти по журналам и дочитать новое. Вызывать не из потока окна — первый проход может быть долгим.</summary>
    public void Scan()
    {
        lock (_gate)
        {
            DateTime cut = DateTime.UtcNow.AddDays(-UsageLedger.KeepDays);
            var files = new List<(string path, string source)>();
            var found = new HashSet<string>();
            foreach (string dir in ClaudeProjectDirs())
            {
                found.Add(Claude);
                files.AddRange(Jsonl(dir, cut).Select(f => (f, Claude)));
            }
            foreach ((string home, string source) in CodexHomes())
            {
                found.Add(source);
                foreach (string sub in new[] { "sessions", "archived_sessions" })
                {
                    string d = Path.Combine(home, sub);
                    if (Directory.Exists(d)) files.AddRange(Jsonl(d, cut).Select(f => (f, source)));
                }
            }
            _found.Clear();
            _found.UnionWith(found);

            // файл стал короче — его переписали: проще и надёжнее пересчитать всё заново
            foreach ((string path, _) in files)
            {
                if (_marks.TryGetValue(path, out FileMark? m) && Length(path) < m.Length)
                {
                    _marks.Clear();
                    _seenClaude.Clear();
                    Ledger.Clear();
                    break;
                }
            }

            foreach ((string path, string source) in files) ReadNew(path, source);
            Ledger.Trim(DateOnly.FromDateTime(DateTime.Now));
            LastScan = DateTime.Now;
        }
    }

    private void ReadNew(string path, string source)
    {
        try
        {
            var info = new FileInfo(path);
            if (!_marks.TryGetValue(path, out FileMark? m)) _marks[path] = m = new FileMark();
            if (info.Length == m.Length && info.LastWriteTimeUtc == m.Written) return;
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            s.Seek(m.Offset, SeekOrigin.Begin);
            var buffer = new byte[s.Length - m.Offset];
            int read = 0;
            while (read < buffer.Length)
            {
                int n = s.Read(buffer, read, buffer.Length - read);
                if (n == 0) break;
                read += n;
            }
            // последняя строка может быть недописана — читаем до последнего перевода строки
            int end = Array.LastIndexOf(buffer, (byte)'\n', read - 1 < 0 ? 0 : read - 1);
            if (end < 0) return;
            string text = Encoding.UTF8.GetString(buffer, 0, end);
            m.Offset += end + 1;
            m.Length = info.Length;
            m.Written = info.LastWriteTimeUtc;
            foreach (string line in text.Split('\n'))
            {
                if (line.Length < 20) continue;
                if (source == Claude)
                {
                    if (ClaudeLogParser.ParseLine(line) is not { } r) continue;
                    if (r.key != null && !_seenClaude.Add(r.key)) continue; // этот ответ уже посчитан
                    Ledger.Add(source, r.record);
                }
                else
                {
                    m.Codex ??= new CodexFileState();
                    if (CodexLogParser.ParseLine(line, m.Codex) is UsageRecord r) Ledger.Add(source, r);
                }
            }
        }
        catch (IOException)
        {
            // файл занят или исчез — в следующий раз
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static long Length(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return long.MaxValue;
        }
    }

    private static IEnumerable<string> Jsonl(string dir, DateTime cutUtc)
    {
        try
        {
            return new DirectoryInfo(dir).EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                .Where(f => f.LastWriteTimeUtc >= cutUtc).OrderBy(f => f.LastWriteTimeUtc).Select(f => f.FullName).ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>projects в папках Claude Code: CLAUDE_CONFIG_DIR (можно несколько через запятую), ~\.claude, ~\.config\claude.</summary>
    private static IEnumerable<string> ClaudeProjectDirs()
    {
        var dirs = new List<string>();
        string? env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(env)) dirs.AddRange(env.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        dirs.Add(Path.Combine(Home, ".claude"));
        dirs.Add(Path.Combine(Home, ".config", "claude"));
        return dirs.Select(d => Path.Combine(d, "projects")).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists);
    }

    /// <summary>Папки Codex: CODEX_HOME и ~\.codex — «codex», папка Капсулки — «capsul».</summary>
    private static IEnumerable<(string home, string source)> CodexHomes()
    {
        string dock = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CapsulDock", "Capsul", "codex-home");
        var list = new List<(string, string)>();
        string? env = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(env)) list.Add((env.Trim(), Codex));
        list.Add((Path.Combine(Home, ".codex"), Codex));
        list.Add((dock, Capsul));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string home, string source) in list)
        {
            string full;
            try
            {
                full = Path.GetFullPath(home).TrimEnd('\\', '/');
            }
            catch
            {
                continue;
            }
            if (Directory.Exists(full) && seen.Add(full)) yield return (full, string.Equals(full, Path.GetFullPath(dock).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) ? Capsul : source);
        }
    }
}
