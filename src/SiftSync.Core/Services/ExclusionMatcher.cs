using System.Text;
using System.Text.RegularExpressions;

namespace SiftSync.Core.Services;

public sealed class ExclusionMatcher
{
    public const int MaxPatternLength = 512;
    public const int MaxRulesPerScope = 2000;
    private const long MaxGitIgnoreFileBytes = 512 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private readonly string? _hardExcludedRelativeSubpath;
    private readonly bool _respectGitIgnore;
    private readonly List<CompiledRule> _userRules;
    private readonly List<GitIgnoreScope> _gitIgnoreScopes;

    /// <summary>
    /// True when a .gitignore file or user exclusion list could not be loaded safely
    /// (e.g. locked, oversized, symlinked, hardlinked, or exceeding rule cap).
    /// Callers MUST fail closed when this is true.
    /// </summary>
    public bool HasLoadError { get; }

    /// <summary>
    /// Human-readable reason when <see cref="HasLoadError"/> is true.
    /// </summary>
    public string? LoadErrorMessage { get; }

    private sealed record CompiledRule(
        string DisplayLabel,
        bool IsNegation,
        bool DirectoryOnly,
        bool MatchAgainstFullRelativePath,
        Regex Regex);

    private sealed record GitIgnoreScope(
        string BaseRelativePath,
        List<CompiledRule> Rules);

    public ExclusionMatcher(
        IEnumerable<string> patterns,
        string? sourceRootPath = null,
        bool respectGitIgnore = false,
        string? autoExcludedRelativeSubpath = null)
    {
        _respectGitIgnore = respectGitIgnore;
        _userRules = new List<CompiledRule>();
        _gitIgnoreScopes = new List<GitIgnoreScope>();

        if (!string.IsNullOrWhiteSpace(autoExcludedRelativeSubpath))
        {
            var normalized = PathNormalizer.NormalizeRelativePath(autoExcludedRelativeSubpath);
            if (!string.IsNullOrEmpty(normalized) && normalized != ".")
            {
                _hardExcludedRelativeSubpath = normalized;
            }
        }

        if (respectGitIgnore && !string.IsNullOrWhiteSpace(sourceRootPath))
        {
            var rootScope = TryLoadGitIgnoreScope(sourceRootPath, baseRelativePath: string.Empty, out var gitError);
            if (gitError is not null)
            {
                HasLoadError = true;
                LoadErrorMessage = gitError;
            }
            else if (rootScope is not null)
            {
                _gitIgnoreScopes.Add(rootScope);
            }
        }

        foreach (var raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            if (_userRules.Count >= MaxRulesPerScope)
            {
                HasLoadError = true;
                LoadErrorMessage ??= $"ユーザー除外ルール数が上限（{MaxRulesPerScope}件）を超えているため、安全のため同期をブロックしました。";
                break;
            }

            AddPattern(_userRules, raw, raw.Trim());
        }
    }

    private ExclusionMatcher(
        string? hardExcludedRelativeSubpath,
        bool respectGitIgnore,
        List<CompiledRule> userRules,
        List<GitIgnoreScope> gitIgnoreScopes,
        bool hasLoadError = false,
        string? loadErrorMessage = null)
    {
        _hardExcludedRelativeSubpath = hardExcludedRelativeSubpath;
        _respectGitIgnore = respectGitIgnore;
        _userRules = userRules;
        _gitIgnoreScopes = gitIgnoreScopes;
        HasLoadError = hasLoadError;
        LoadErrorMessage = loadErrorMessage;
    }

    /// <summary>
    /// Creates a child matcher incorporating a subdirectory's .gitignore file (if present and safe),
    /// while preserving all parent scopes, user exclusion rules, and the un-overridable nested destination lock.
    /// Returns a fail-closed matcher with <see cref="HasLoadError"/>=true if a subdirectory .gitignore
    /// exists but cannot be safely loaded.
    /// </summary>
    public ExclusionMatcher CreateChildScope(string directoryFullPath, string directoryRelativePath)
    {
        if (!_respectGitIgnore || string.IsNullOrWhiteSpace(directoryFullPath))
        {
            return this;
        }

        var normalizedBase = PathNormalizer.NormalizeRelativePath(directoryRelativePath);
        if (string.IsNullOrEmpty(normalizedBase) || normalizedBase == ".")
        {
            return this;
        }

        var childScope = TryLoadGitIgnoreScope(directoryFullPath, normalizedBase, out var gitError);
        if (gitError is not null)
        {
            return new ExclusionMatcher(
                _hardExcludedRelativeSubpath,
                _respectGitIgnore,
                _userRules,
                _gitIgnoreScopes,
                hasLoadError: true,
                loadErrorMessage: gitError);
        }

        if (childScope is null)
        {
            return this;
        }

        var combinedScopes = new List<GitIgnoreScope>(_gitIgnoreScopes.Count + 1);
        combinedScopes.AddRange(_gitIgnoreScopes);
        combinedScopes.Add(childScope);

        return new ExclusionMatcher(
            _hardExcludedRelativeSubpath,
            _respectGitIgnore,
            _userRules,
            combinedScopes,
            HasLoadError,
            LoadErrorMessage);
    }

    public static bool ValidateUserPattern(string? rawPattern, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawPattern))
        {
            error = "除外パターンが空です。";
            return false;
        }

        if (rawPattern.Contains('\r') || rawPattern.Contains('\n'))
        {
            error = "除外パターンに改行文字は含められません。";
            return false;
        }

        var trimmed = rawPattern.Trim();
        if (trimmed.Length > MaxPatternLength)
        {
            error = $"除外パターンは {MaxPatternLength} 文字以内で入力してください。";
            return false;
        }

        if (trimmed.StartsWith('#'))
        {
            error = "# で始まるコメント行は除外パターンとして登録できません。";
            return false;
        }

        var body = trimmed.StartsWith('!') ? trimmed[1..].Trim() : trimmed;
        body = body.Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(body))
        {
            error = "有効なファイル名またはグロブパターンを入力してください。";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Builds an anchored relative-path exclusion pattern for a specific tree node
    /// (e.g. "/docs/private/" for a directory, "/src/secret.txt" for a file).
    /// Escapes '[' as '[[]' so paths containing brackets (e.g. "app/[id]/page.tsx") match literally.
    /// </summary>
    public static string? BuildExactPathPattern(string? relativePath, bool isDirectory)
    {
        if (!PathNormalizer.TryNormalizeSafeRelativePath(relativePath, out var normalized) || normalized == ".")
        {
            return null;
        }

        var escaped = normalized.Contains('[')
            ? normalized.Replace("[", "[[]", StringComparison.Ordinal)
            : normalized;

        var pattern = isDirectory ? $"/{escaped}/" : $"/{escaped}";
        return ValidateUserPattern(pattern, out _) ? pattern : null;
    }

    /// <summary>
    /// Builds an extension exclusion pattern (e.g. "*.bak") for a regular file with an extension.
    /// Returns null for directories, extensionless files, or dotfiles without a base name (e.g. ".env").
    /// </summary>
    public static string? BuildExtensionPattern(string? fileNameOrRelativePath)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrRelativePath))
        {
            return null;
        }

        var normalized = fileNameOrRelativePath.Trim().Replace('\\', '/');
        if (normalized.EndsWith('/'))
        {
            return null;
        }

        var lastSlash = normalized.LastIndexOf('/');
        var fileName = lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(baseName) || string.IsNullOrEmpty(ext) || ext == ".")
        {
            return null;
        }

        if (ext.IndexOfAny(['/', '\\', '*', '?', '[', ']', '\r', '\n']) >= 0 || ext.Any(char.IsWhiteSpace))
        {
            return null;
        }

        var pattern = $"*{ext}";
        return ValidateUserPattern(pattern, out _) ? pattern : null;
    }

    private static GitIgnoreScope? TryLoadGitIgnoreScope(
        string dirFullPath,
        string baseRelativePath,
        out string? errorMessage)
    {
        errorMessage = null;
        var gitIgnorePath = Path.Combine(dirFullPath, ".gitignore");
        if (!File.Exists(gitIgnorePath))
        {
            return null;
        }

        var labelPrefix = string.IsNullOrEmpty(baseRelativePath)
            ? ".gitignore"
            : $"{baseRelativePath}/.gitignore";

        try
        {
            // Fast check before opening
            var attrs = File.GetAttributes(gitIgnorePath);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            {
                errorMessage = $"{labelPrefix} がシンボリックリンクまたは特殊ファイルのため、安全のため読み取りをブロックしました。";
                return null;
            }

            string? canonicalDir = null;
            if (PathNormalizer.TryResolveRealPath(dirFullPath, out var resolvedDir))
            {
                canonicalDir = resolvedDir;
            }

            // Open stream directly and verify opened handle (mitigates TOCTOU symlink/hardlink swaps)
            using var stream = new FileStream(
                gitIgnorePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 16384);

            NativeFileSafety.VerifySafeReadHandle(stream.SafeFileHandle, canonicalDir, labelPrefix);

            // Bounded stream read (fail-closed if file exceeds MaxGitIgnoreFileBytes)
            using var ms = new MemoryStream();
            var buffer = new byte[16384];
            long totalRead = 0;
            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalRead += bytesRead;
                if (totalRead > MaxGitIgnoreFileBytes)
                {
                    errorMessage = $"{labelPrefix} のサイズが上限（{MaxGitIgnoreFileBytes / 1024} KB）を超えているため、誤同期防止のためブロックしました。";
                    return null;
                }
                ms.Write(buffer, 0, bytesRead);
            }

            ms.Position = 0;
            var rules = new List<CompiledRule>();
            using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
            {
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                {
                    continue;
                }

                if (rules.Count >= MaxRulesPerScope)
                {
                    errorMessage = $"{labelPrefix} のルール数が上限（{MaxRulesPerScope}件）を超えているため、誤同期防止のためブロックしました。";
                    return null;
                }

                AddPattern(rules, trimmed, $"{labelPrefix}: {trimmed}");
            }

            return rules.Count > 0 ? new GitIgnoreScope(baseRelativePath, rules) : null;
        }
        catch (Exception ex)
        {
            // Fail-closed: never silently drop .gitignore rules on transient locks or read errors
            errorMessage = $"{labelPrefix} の読み取りに失敗したため、誤同期防止のためブロックしました: {ex.Message}";
            return null;
        }
    }

    private static void AddPattern(List<CompiledRule> targetList, string rawPattern, string label)
    {
        var pattern = rawPattern.Trim();
        if (string.IsNullOrEmpty(pattern) || pattern.StartsWith('#') || pattern.Length > MaxPatternLength)
        {
            return;
        }

        var isNegation = false;
        if (pattern.StartsWith('!'))
        {
            isNegation = true;
            pattern = pattern[1..].Trim();
            if (string.IsNullOrEmpty(pattern))
            {
                return;
            }
        }

        // Preserve gitignore leading escape for literal '#' or '!' (e.g. "\#temp", "\!important")
        var escapedLeadingSpecial = pattern.StartsWith(@"\#", StringComparison.Ordinal) ||
                                    pattern.StartsWith(@"\!", StringComparison.Ordinal);
        if (escapedLeadingSpecial)
        {
            pattern = pattern[1..];
        }

        pattern = pattern.Replace('\\', '/');

        var directoryOnly = pattern.EndsWith('/');
        if (directoryOnly)
        {
            pattern = pattern.TrimEnd('/');
        }

        var anchored = pattern.StartsWith('/');
        if (anchored)
        {
            pattern = pattern.TrimStart('/');
        }

        if (string.IsNullOrEmpty(pattern))
        {
            return;
        }

        var hasSlash = pattern.Contains('/');
        var matchFullPath = anchored || hasSlash;

        var regex = GlobToRegex(pattern, matchFullPath);
        targetList.Add(new CompiledRule(label, isNegation, directoryOnly, matchFullPath, regex));
    }

    public bool IsExcluded(string relativePath, bool isDirectory, out string? matchedRule)
    {
        matchedRule = null;
        var normalized = PathNormalizer.NormalizeRelativePath(relativePath);
        if (string.IsNullOrEmpty(normalized) || normalized == ".")
        {
            return false;
        }

        // Fail-closed: if .gitignore or rule loading failed, never allow files through silently
        if (HasLoadError)
        {
            matchedRule = LoadErrorMessage ?? "除外ルールの読み込みエラー（フェイルクローズ保護）";
            return true;
        }

        // 1. Un-overridable hard lock: nested destination directory can NEVER be un-excluded
        if (!string.IsNullOrEmpty(_hardExcludedRelativeSubpath) &&
            PathNormalizer.IsSameOrDescendantRelative(normalized, _hardExcludedRelativeSubpath))
        {
            matchedRule = "同期先フォルダ（再帰防止）";
            return true;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var fileName = segments[^1];

        // 2. User explicit exclusion rules have highest priority over .gitignore
        //    (so a repo's .gitignore negation like "!.env" can NEVER bypass user's security rules!)
        if (EvaluateRuleList(_userRules, normalized, segments, fileName, isDirectory, initialExcluded: false, initialLabel: null, out var userMatched))
        {
            matchedRule = userMatched;
            return true;
        }

        // 3. .gitignore rules evaluated in hierarchical scope order (root -> nested subdirectories)
        if (_gitIgnoreScopes.Count > 0)
        {
            var excluded = false;
            string? gitMatched = null;

            foreach (var scope in _gitIgnoreScopes)
            {
                string scopedPath;
                if (string.IsNullOrEmpty(scope.BaseRelativePath))
                {
                    scopedPath = normalized;
                }
                else
                {
                    var prefix = scope.BaseRelativePath + "/";
                    if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    scopedPath = normalized[prefix.Length..];
                    if (string.IsNullOrEmpty(scopedPath))
                    {
                        continue;
                    }
                }

                var scopedSegments = scopedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var scopedFileName = scopedSegments[^1];

                excluded = EvaluateRuleList(
                    scope.Rules,
                    scopedPath,
                    scopedSegments,
                    scopedFileName,
                    isDirectory,
                    excluded,
                    gitMatched,
                    out gitMatched);
            }

            if (excluded)
            {
                matchedRule = gitMatched;
                return true;
            }
        }

        return false;
    }

    private static bool EvaluateRuleList(
        List<CompiledRule> rules,
        string normalized,
        string[] segments,
        string fileName,
        bool isDirectory,
        bool initialExcluded,
        string? initialLabel,
        out string? matchedRule)
    {
        var excluded = initialExcluded;
        var lastMatched = initialExcluded ? initialLabel : null;

        foreach (var rule in rules)
        {
            bool matched;
            try
            {
                if (rule.IsNegation)
                {
                    // Security: negation rules MUST only match the item itself, NEVER an ancestor directory,
                    // otherwise a negation like "!app" would accidentally un-exclude "app/.env" or "app/foo.secret".
                    if (rule.DirectoryOnly && !isDirectory)
                    {
                        matched = false;
                    }
                    else
                    {
                        matched = rule.MatchAgainstFullRelativePath
                            ? rule.Regex.IsMatch(normalized)
                            : rule.Regex.IsMatch(fileName);
                    }
                }
                else if (rule.MatchAgainstFullRelativePath)
                {
                    matched = rule.DirectoryOnly
                        ? MatchDirectoryAncestorsOrSelf(normalized, isDirectory, rule.Regex)
                        : rule.Regex.IsMatch(normalized) || MatchAnyAncestorPrefix(normalized, rule.Regex);
                }
                else if (rule.DirectoryOnly)
                {
                    var limit = isDirectory ? segments.Length : segments.Length - 1;
                    matched = false;
                    for (var i = 0; i < limit; i++)
                    {
                        if (rule.Regex.IsMatch(segments[i]))
                        {
                            matched = true;
                            break;
                        }
                    }
                }
                else
                {
                    matched = rule.Regex.IsMatch(fileName);
                    if (!matched)
                    {
                        for (var i = 0; i < segments.Length - 1; i++)
                        {
                            if (rule.Regex.IsMatch(segments[i]))
                            {
                                matched = true;
                                break;
                            }
                        }
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Fail-closed for exclusion rules on pathological patterns; ignore timeout on negation rules
                matched = !rule.IsNegation;
            }

            if (matched)
            {
                if (rule.IsNegation)
                {
                    excluded = false;
                    lastMatched = null;
                }
                else
                {
                    excluded = true;
                    lastMatched = rule.DisplayLabel;
                }
            }
        }

        matchedRule = excluded ? lastMatched : null;
        return excluded;
    }

    private static bool MatchAnyAncestorPrefix(string normalizedPath, Regex regex)
    {
        var idx = normalizedPath.IndexOf('/');
        while (idx > 0)
        {
            var prefix = normalizedPath[..idx];
            if (regex.IsMatch(prefix))
            {
                return true;
            }
            idx = normalizedPath.IndexOf('/', idx + 1);
        }

        return false;
    }

    private static bool MatchDirectoryAncestorsOrSelf(string normalizedPath, bool isDirectory, Regex regex)
    {
        if (isDirectory && regex.IsMatch(normalizedPath))
        {
            return true;
        }

        return MatchAnyAncestorPrefix(normalizedPath, regex);
    }

    private static Regex GlobToRegex(string glob, bool matchFullPath)
    {
        // Collapse excessive wildcards and use linear-time NonBacktracking engine to eliminate ReDoS
        var sanitized = CollapseExcessiveWildcards(glob);
        var regexPattern = BuildGlobRegexPattern(sanitized, matchFullPath, allowCharClasses: true);

        try
        {
            return new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, RegexTimeout);
        }
        catch (ArgumentException)
        {
            // Fallback for malformed character ranges (e.g. [z-a]): treat brackets literally
            var safePattern = BuildGlobRegexPattern(sanitized, matchFullPath, allowCharClasses: false);
            return new Regex(safePattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, RegexTimeout);
        }
    }

    private static string BuildGlobRegexPattern(string sanitized, bool matchFullPath, bool allowCharClasses)
    {
        var sb = new StringBuilder();
        sb.Append('^');

        for (var i = 0; i < sanitized.Length; i++)
        {
            var c = sanitized[i];
            if (c == '*')
            {
                if (i + 1 < sanitized.Length && sanitized[i + 1] == '*')
                {
                    if (i + 2 < sanitized.Length && sanitized[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i += 1;
                    }
                }
                else
                {
                    sb.Append(matchFullPath ? "[^/]*" : ".*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else if (allowCharClasses && c == '[')
            {
                var closeIdx = FindClosingBracket(sanitized, i);
                if (closeIdx > i + 1)
                {
                    AppendGlobCharClass(sb, sanitized.AsSpan(i + 1, closeIdx - i - 1));
                    i = closeIdx;
                }
                else
                {
                    sb.Append(@"\[");
                }
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        return sb.ToString();
    }

    private static int FindClosingBracket(string pattern, int openIndex)
    {
        var start = openIndex + 1;
        if (start < pattern.Length && (pattern[start] == '!' || pattern[start] == '^'))
        {
            start++;
        }

        // First character after '[' or '[!' may be ']' literally
        if (start < pattern.Length && pattern[start] == ']')
        {
            start++;
        }

        for (var j = start; j < pattern.Length; j++)
        {
            if (pattern[j] == '/')
            {
                return -1;
            }
            if (pattern[j] == ']')
            {
                return j;
            }
        }

        return -1;
    }

    private static void AppendGlobCharClass(StringBuilder sb, ReadOnlySpan<char> content)
    {
        var negated = content.Length > 0 && (content[0] == '!' || content[0] == '^');
        var body = negated ? content[1..] : content;
        if (body.IsEmpty)
        {
            sb.Append(@"\[");
            return;
        }

        sb.Append('[');
        if (negated)
        {
            // Never allow negated gitignore character classes to match '/'
            sb.Append("^/");
        }

        for (var k = 0; k < body.Length; k++)
        {
            var ch = body[k];
            if (ch == '\\' || ch == '[' || ch == ']')
            {
                sb.Append('\\').Append(ch);
            }
            else if (ch == '^' && !negated && k == 0)
            {
                sb.Append(@"\^");
            }
            else
            {
                sb.Append(ch);
            }
        }

        sb.Append(']');
    }

    private static string CollapseExcessiveWildcards(string glob)
    {
        var sb = new StringBuilder(glob.Length);
        var starRun = 0;
        foreach (var c in glob)
        {
            if (c == '*')
            {
                starRun++;
                if (starRun <= 2)
                {
                    sb.Append(c);
                }
            }
            else
            {
                starRun = 0;
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
