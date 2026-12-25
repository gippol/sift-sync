using System.Text;
using System.Text.RegularExpressions;

namespace SiftSync.Core.Services;

public sealed class ExclusionMatcher
{
    public const int MaxPatternLength = 512;
    private const long MaxGitIgnoreFileBytes = 512 * 1024;
    private const int MaxRulesPerScope = 2000;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private readonly string? _hardExcludedRelativeSubpath;
    private readonly bool _respectGitIgnore;
    private readonly List<CompiledRule> _userRules;
    private readonly List<GitIgnoreScope> _gitIgnoreScopes;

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
            var rootScope = TryLoadGitIgnoreScope(sourceRootPath, baseRelativePath: string.Empty);
            if (rootScope is not null)
            {
                _gitIgnoreScopes.Add(rootScope);
            }
        }

        foreach (var raw in patterns)
        {
            if (_userRules.Count >= MaxRulesPerScope)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(raw)) continue;
            AddPattern(_userRules, raw, raw.Trim());
        }
    }

    private ExclusionMatcher(
        string? hardExcludedRelativeSubpath,
        bool respectGitIgnore,
        List<CompiledRule> userRules,
        List<GitIgnoreScope> gitIgnoreScopes)
    {
        _hardExcludedRelativeSubpath = hardExcludedRelativeSubpath;
        _respectGitIgnore = respectGitIgnore;
        _userRules = userRules;
        _gitIgnoreScopes = gitIgnoreScopes;
    }

    /// <summary>
    /// Creates a child matcher incorporating a subdirectory's .gitignore file (if present and safe),
    /// while preserving all parent scopes, user exclusion rules, and the un-overridable nested destination lock.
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

        var childScope = TryLoadGitIgnoreScope(directoryFullPath, normalizedBase);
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
            combinedScopes);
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

    private static GitIgnoreScope? TryLoadGitIgnoreScope(string dirFullPath, string baseRelativePath)
    {
        var gitIgnorePath = Path.Combine(dirFullPath, ".gitignore");
        if (!File.Exists(gitIgnorePath))
        {
            return null;
        }

        try
        {
            // Guard against symlinked .gitignore pointing outside repo and DoS from huge files
            var info = new FileInfo(gitIgnorePath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (info.Attributes & FileAttributes.Directory) != 0 ||
                info.Length > MaxGitIgnoreFileBytes)
            {
                return null;
            }

            var rules = new List<CompiledRule>();
            var labelPrefix = string.IsNullOrEmpty(baseRelativePath)
                ? ".gitignore"
                : $"{baseRelativePath}/.gitignore";

            foreach (var line in File.ReadLines(gitIgnorePath))
            {
                if (rules.Count >= MaxRulesPerScope)
                {
                    break;
                }

                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                {
                    continue;
                }

                AddPattern(rules, trimmed, $"{labelPrefix}: {trimmed}");
            }

            return rules.Count > 0 ? new GitIgnoreScope(baseRelativePath, rules) : null;
        }
        catch
        {
            // Ignore unreadable .gitignore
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
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, RegexTimeout);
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
