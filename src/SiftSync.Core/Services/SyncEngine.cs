using System.Security.Cryptography;
using SiftSync.Core.Models;

namespace SiftSync.Core.Services;

public sealed record PathValidationResult(
    bool IsBlocked,
    List<string> Warnings,
    string? RelativeDestinationInsideSource);

public sealed class SyncEngine
{
    public const int MaxDirectoryDepth = 64;
    private const int CopyRetryCount = 3;
    private const int CopyRetryDelayMs = 150;
    private const int StreamBufferSize = 81920;
    private static readonly TimeSpan TimestampFallbackTolerance = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ExactTimestampTolerance = TimeSpan.FromMilliseconds(1);

    private static readonly HashSet<string> HighRiskReverseSyncExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ps1", ".psm1", ".psd1", ".bat", ".cmd", ".vbs", ".vbe", ".wsf", ".wsh",
        ".exe", ".dll", ".msi", ".msp", ".scr", ".com", ".pif", ".reg", ".lnk", ".hta"
    };

    public PathValidationResult ValidatePaths(SyncProfile profile, IEnumerable<SyncProfile>? otherProfiles = null)
    {
        var warnings = new List<string>();

        if (!PathNormalizer.TryNormalizeFullPath(profile.SourcePath, out var sourceFull, out var sourceErr))
        {
            warnings.Add($"同期元フォルダが正しくありません: {sourceErr}");
            return new PathValidationResult(true, warnings, null);
        }

        if (!Directory.Exists(sourceFull))
        {
            warnings.Add($"同期元フォルダが見つかりません: {sourceFull}");
            return new PathValidationResult(true, warnings, null);
        }

        if (!PathNormalizer.TryNormalizeFullPath(profile.DestinationPath, out var destFull, out var destErr))
        {
            warnings.Add($"同期先フォルダが正しくありません: {destErr}");
            return new PathValidationResult(true, warnings, null);
        }

        if (File.Exists(destFull))
        {
            warnings.Add("同期先に指定されたパスには既存のファイルが存在します。フォルダを指定してください。");
            return new PathValidationResult(true, warnings, null);
        }

        if (PathNormalizer.IsProtectedSystemOrRootPath(destFull, out var protectedReason))
        {
            warnings.Add(protectedReason!);
            return new PathValidationResult(true, warnings, null);
        }

        // Security: block if destination itself or ANY existing ancestor directory is a symlink/junction (fail-closed)
        if (PathNormalizer.HasReparsePointInPathOrAncestors(destFull))
        {
            warnings.Add("安全のため、シンボリックリンク／ジャンクション自体やその配下を同期先に指定することはできません。");
            return new PathValidationResult(true, warnings, null);
        }

        // Resolve canonical real paths (expands 8.3 short names, subst drives, ancestor & leaf symlinks; fails closed on UNC)
        if (!PathNormalizer.TryResolveRealPath(sourceFull, out var realSource) ||
            !PathNormalizer.TryResolveRealPath(destFull, out var realDest))
        {
            warnings.Add("フォルダの実体パスの検証に失敗しました（UNCリンク先やアクセス権限を確認してください）。");
            return new PathValidationResult(true, warnings, null);
        }

        if (PathNormalizer.IsProtectedSystemOrRootPath(realDest, out var realProtectedReason))
        {
            warnings.Add(realProtectedReason!);
            return new PathValidationResult(true, warnings, null);
        }

        if (PathNormalizer.IsSamePath(sourceFull, destFull) || PathNormalizer.IsSamePath(realSource, realDest))
        {
            warnings.Add("同期元と同期先に同じフォルダは指定できません。");
            return new PathValidationResult(true, warnings, null);
        }

        if (PathNormalizer.IsSubPathOf(sourceFull, destFull) || PathNormalizer.IsSubPathOf(realSource, realDest))
        {
            warnings.Add("同期先フォルダの中に同期元フォルダが含まれているため、安全のため同期をブロックしました。");
            return new PathValidationResult(true, warnings, null);
        }

        // Engine-level cross-profile destination overlap guard (prevents settings.json tampering or alias collisions)
        if (otherProfiles is not null)
        {
            foreach (var other in otherProfiles)
            {
                if (other is null || other.Id == profile.Id) continue;
                if (!PathNormalizer.TryNormalizeFullPath(other.DestinationPath, out var otherDest, out _)) continue;
                var hasOtherReal = PathNormalizer.TryResolveRealPath(otherDest, out var otherRealDest);

                var overlapsNormalized =
                    PathNormalizer.IsSamePath(destFull, otherDest) ||
                    PathNormalizer.IsSubPathOf(destFull, otherDest) ||
                    PathNormalizer.IsSubPathOf(otherDest, destFull);

                var overlapsReal = hasOtherReal && (
                    PathNormalizer.IsSamePath(realDest, otherRealDest) ||
                    PathNormalizer.IsSubPathOf(realDest, otherRealDest) ||
                    PathNormalizer.IsSubPathOf(otherRealDest, realDest));

                if (overlapsNormalized || overlapsReal)
                {
                    warnings.Add($"別のプロファイル「{other.Name}」と同期先フォルダが重複または包含関係にあるため、誤削除防止のためブロックしました。");
                    return new PathValidationResult(true, warnings, null);
                }
            }
        }

        string? relDestInsideSource = null;
        if (PathNormalizer.IsSubPathOf(destFull, sourceFull))
        {
            var rel = Path.GetRelativePath(sourceFull, destFull);
            relDestInsideSource = PathNormalizer.NormalizeRelativePath(rel);
            warnings.Add($"同期先フォルダが同期元フォルダ内にあります（{relDestInsideSource} は自動で除外されます）。");
        }
        else if (PathNormalizer.IsSubPathOf(realDest, realSource))
        {
            var rel = Path.GetRelativePath(realSource, realDest);
            relDestInsideSource = PathNormalizer.NormalizeRelativePath(rel);
            warnings.Add($"同期先フォルダが同期元フォルダの実体内にあります（{relDestInsideSource} は自動で除外されます）。");
        }

        return new PathValidationResult(false, warnings, relDestInsideSource);
    }

    public ScanResult Scan(SyncProfile profile, CancellationToken ct = default)
        => Scan(profile, otherProfiles: null, ct);

    public ScanResult Scan(SyncProfile profile, IEnumerable<SyncProfile>? otherProfiles, CancellationToken ct = default)
    {
        var validation = ValidatePaths(profile, otherProfiles);
        var summary = new SyncSummary
        {
            LastSyncedAt = profile.LastSyncedAt,
            CleanOrphansPlanned = profile.CleanOrphansInDestination,
            HasBlockingSafetyError = validation.IsBlocked,
            SafetyWarnings = [.. validation.Warnings]
        };

        var result = new ScanResult { Summary = summary };

        if (validation.IsBlocked)
        {
            return result;
        }

        var sourceRoot = PathNormalizer.NormalizeFullPath(profile.SourcePath);
        var destRoot = PathNormalizer.NormalizeFullPath(profile.DestinationPath);
        if (!PathNormalizer.TryResolveRealPath(sourceRoot, out var realSourceRoot) ||
            !PathNormalizer.TryResolveRealPath(destRoot, out var realDestRoot))
        {
            summary.HasBlockingSafetyError = true;
            summary.SafetyWarnings.Add("フォルダの実体パスの検証に失敗しました。");
            return result;
        }

        var matcher = new ExclusionMatcher(
            profile.ExcludePatterns,
            sourceRoot,
            profile.RespectGitIgnore,
            validation.RelativeDestinationInsideSource);

        if (matcher.HasLoadError)
        {
            summary.HasBlockingSafetyError = true;
            summary.SafetyWarnings.Add(matcher.LoadErrorMessage ?? "除外ルールの読み込みに失敗したため、安全のためスキャンをブロックしました。");
            return result;
        }

        var selectedRelativeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var rootChildren = ScanDirectory(
            sourceRoot,
            sourceRoot,
            realSourceRoot,
            destRoot,
            realDestRoot,
            profile,
            matcher,
            selectedRelativeFiles,
            summary,
            depth: 0,
            ct);

        result.RootNodes = rootChildren;

        // Detect orphan files in destination
        if (Directory.Exists(destRoot))
        {
            ScanDestinationOrphans(destRoot, destRoot, selectedRelativeFiles, summary, depth: 0, ct);
        }

        return result;
    }

    public Task<SyncResult> SynchronizeAsync(SyncProfile profile, CancellationToken ct = default)
        => SynchronizeCoreAsync(profile, otherProfiles: null, normalizedScope: null, ct);

    public Task<SyncResult> SynchronizeAsync(
        SyncProfile profile,
        IEnumerable<SyncProfile>? otherProfiles,
        CancellationToken ct = default)
        => SynchronizeCoreAsync(profile, otherProfiles, normalizedScope: null, ct);

    public Task<SyncResult> SynchronizePathAsync(
        SyncProfile profile,
        string scopeRelativePath,
        IEnumerable<SyncProfile>? otherProfiles = null,
        CancellationToken ct = default)
    {
        if (!PathNormalizer.TryNormalizeSafeRelativePath(scopeRelativePath, out var normalizedScope))
        {
            var blocked = new SyncResult
            {
                BlockedBySafetyCheck = true,
                SafetyErrorMessage = "不正な相対パスが指定されたため同期をブロックしました。"
            };
            blocked.Logs.Add(new SyncLogEntry
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Action = SyncLogAction.Error,
                RelativePath = scopeRelativePath ?? string.Empty,
                Message = blocked.SafetyErrorMessage
            });
            return Task.FromResult(blocked);
        }

        var effectiveScope = normalizedScope == "." ? null : normalizedScope;
        return SynchronizeCoreAsync(profile, otherProfiles, effectiveScope, ct);
    }

    private async Task<SyncResult> SynchronizeCoreAsync(
        SyncProfile profile,
        IEnumerable<SyncProfile>? otherProfiles,
        string? normalizedScope,
        CancellationToken ct)
    {
        var syncResult = new SyncResult();
        var validation = ValidatePaths(profile, otherProfiles);

        if (validation.IsBlocked)
        {
            syncResult.BlockedBySafetyCheck = true;
            syncResult.SafetyErrorMessage = string.Join(" ", validation.Warnings);
            syncResult.Logs.Add(new SyncLogEntry
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Action = SyncLogAction.Error,
                Message = syncResult.SafetyErrorMessage
            });
            return syncResult;
        }

        var scan = Scan(profile, otherProfiles, ct);
        if (scan.Summary.HasBlockingSafetyError)
        {
            syncResult.BlockedBySafetyCheck = true;
            syncResult.SafetyErrorMessage = string.Join(" ", scan.Summary.SafetyWarnings);
            syncResult.Logs.Add(new SyncLogEntry
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Action = SyncLogAction.Error,
                Message = syncResult.SafetyErrorMessage
            });
            return syncResult;
        }

        var sourceRoot = PathNormalizer.NormalizeFullPath(profile.SourcePath);
        var destRoot = PathNormalizer.NormalizeFullPath(profile.DestinationPath);

        try
        {
            // Re-verify before creating destination directory to prevent TOCTOU junction creation
            if (PathNormalizer.HasReparsePointInPathOrAncestors(destRoot))
            {
                throw new UnauthorizedAccessException("同期先パスにシンボリックリンク／ジャンクションが検出されたためブロックしました。");
            }

            Directory.CreateDirectory(destRoot);
        }
        catch (Exception ex)
        {
            syncResult.ErrorCount++;
            syncResult.Logs.Add(new SyncLogEntry
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Action = SyncLogAction.Error,
                Message = $"同期先フォルダの作成に失敗しました: {ex.Message}"
            });
            return syncResult;
        }

        if (!PathNormalizer.TryResolveRealPath(sourceRoot, out var realSourceRoot) ||
            !PathNormalizer.TryResolveRealPath(destRoot, out var realDestRoot))
        {
            syncResult.BlockedBySafetyCheck = true;
            syncResult.SafetyErrorMessage = "同期フォルダの実体パスの検証に失敗したため同期をブロックしました。";
            syncResult.Logs.Add(new SyncLogEntry
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Action = SyncLogAction.Error,
                Message = syncResult.SafetyErrorMessage
            });
            return syncResult;
        }

        var filesToCopy = new List<FileTreeNode>();
        CollectFilesToCopy(scan.RootNodes, filesToCopy);
        if (!string.IsNullOrEmpty(normalizedScope))
        {
            filesToCopy = filesToCopy
                .Where(f => PathNormalizer.IsSameOrDescendantRelative(f.RelativePath, normalizedScope))
                .ToList();
        }

        foreach (var fileNode in filesToCopy)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                if (!PathNormalizer.TryCombineUnderRoot(destRoot, fileNode.RelativePath, out var targetPath))
                {
                    throw new UnauthorizedAccessException("同期先フォルダ外への不正な相対パスが検出されたためブロックしました。");
                }

                // Defense-in-depth: re-verify source containment, symlink absence, and destination containment
                EnsureSafeCopyEndpoints(sourceRoot, fileNode.FullPath, destRoot, targetPath);

                await CopyFileAtomicallyWithRetryAsync(
                    sourceRoot,
                    realSourceRoot,
                    fileNode.FullPath,
                    destRoot,
                    realDestRoot,
                    targetPath,
                    ct).ConfigureAwait(false);
                syncResult.CopiedCount++;
                syncResult.Logs.Add(new SyncLogEntry
                {
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                    Action = SyncLogAction.Copied,
                    RelativePath = fileNode.RelativePath,
                    Message = fileNode.Status == FileSyncStatus.MissingInTarget
                        ? "新規コピー完了"
                        : "更新ファイルを同期"
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                syncResult.ErrorCount++;
                syncResult.Logs.Add(new SyncLogEntry
                {
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                    Action = SyncLogAction.Error,
                    RelativePath = fileNode.RelativePath,
                    Message = $"コピー失敗: {ex.Message}"
                });
            }
        }

        var orphansToDelete = profile.CleanOrphansInDestination
            ? (string.IsNullOrEmpty(normalizedScope)
                ? scan.Summary.OrphanRelativePaths
                : scan.Summary.OrphanRelativePaths
                    .Where(p => PathNormalizer.IsSameOrDescendantRelative(p, normalizedScope))
                    .ToList())
            : [];

        if (orphansToDelete.Count > 0)
        {
            foreach (var orphanRel in orphansToDelete)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    if (!PathNormalizer.TryCombineUnderRoot(destRoot, orphanRel, out var targetPath))
                    {
                        throw new UnauthorizedAccessException("同期先フォルダ外への不正な削除パスが検出されたためブロックしました。");
                    }

                    EnsureSafeDestinationTarget(destRoot, targetPath, allowReparsePointFile: false);
                    await DeleteFileWithRetryAsync(destRoot, realDestRoot, targetPath, ct).ConfigureAwait(false);
                    syncResult.DeletedCount++;
                    syncResult.Logs.Add(new SyncLogEntry
                    {
                        ProfileId = profile.Id,
                        ProfileName = profile.Name,
                        Action = SyncLogAction.Deleted,
                        RelativePath = orphanRel,
                        Message = "対象外ファイルを同期先から削除"
                    });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    syncResult.ErrorCount++;
                    syncResult.Logs.Add(new SyncLogEntry
                    {
                        ProfileId = profile.Id,
                        ProfileName = profile.Name,
                        Action = SyncLogAction.Error,
                        RelativePath = orphanRel,
                        Message = $"削除失敗: {ex.Message}"
                    });
                }
            }

            if (string.IsNullOrEmpty(normalizedScope))
            {
                PruneEmptyDirectories(destRoot, depth: 0, ct);
            }
            else if (PathNormalizer.TryCombineUnderRoot(destRoot, normalizedScope, out var scopedDestPath))
            {
                if (Directory.Exists(scopedDestPath) &&
                    !PathNormalizer.HasReparsePointInPathOrAncestors(scopedDestPath))
                {
                    PruneEmptyDirectories(scopedDestPath, depth: 0, ct);
                }

                PruneEmptyAncestorsUpToRoot(destRoot, scopedDestPath, ct);
            }
        }

        syncResult.CompletedAt = DateTimeOffset.Now;
        if (syncResult.ErrorCount == 0 && string.IsNullOrEmpty(normalizedScope))
        {
            profile.LastSyncedAt = syncResult.CompletedAt;
        }

        if (syncResult.CopiedCount == 0 && syncResult.DeletedCount == 0 && syncResult.ErrorCount == 0)
        {
            syncResult.Logs.Add(new SyncLogEntry
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Action = SyncLogAction.Info,
                RelativePath = normalizedScope ?? string.Empty,
                Message = string.IsNullOrEmpty(normalizedScope)
                    ? "すべての選択済みファイルは最新です"
                    : "対象項目は最新です"
            });
        }

        return syncResult;
    }

    public PathValidationResult ValidateReverseSyncPaths(SyncProfile profile, IEnumerable<SyncProfile>? otherProfiles = null)
    {
        var baseValidation = ValidatePaths(profile, otherProfiles);
        if (baseValidation.IsBlocked)
        {
            return baseValidation;
        }

        var warnings = new List<string>(baseValidation.Warnings);
        var sourceFull = PathNormalizer.NormalizeFullPath(profile.SourcePath);

        if (PathNormalizer.IsProtectedSystemOrRootPath(sourceFull, out var protectedSourceReason, targetLabel: "書き戻し先（同期元）"))
        {
            return new PathValidationResult(
                true,
                [protectedSourceReason!],
                null);
        }

        if (PathNormalizer.HasReparsePointInPathOrAncestors(sourceFull))
        {
            return new PathValidationResult(
                true,
                ["安全のため、シンボリックリンク／ジャンクション自体やその配下にある同期元フォルダへは書き戻しできません。"],
                null);
        }

        if (!PathNormalizer.TryResolveRealPath(sourceFull, out var realSource))
        {
            return new PathValidationResult(
                true,
                ["同期元フォルダの実体パスの検証に失敗しました。アクセス権限を確認してください。"],
                null);
        }

        if (PathNormalizer.IsProtectedSystemOrRootPath(realSource, out var realProtectedSourceReason, targetLabel: "書き戻し先（同期元）"))
        {
            return new PathValidationResult(
                true,
                [realProtectedSourceReason!],
                null);
        }

        return new PathValidationResult(false, warnings, baseValidation.RelativeDestinationInsideSource);
    }

    public ReverseSyncPlan PlanReverseSync(SyncProfile profile, CancellationToken ct = default)
        => PlanReverseSync(profile, otherProfiles: null, ct);

    public ReverseSyncPlan PlanReverseSync(
        SyncProfile profile,
        IEnumerable<SyncProfile>? otherProfiles,
        CancellationToken ct = default)
    {
        var validation = ValidateReverseSyncPaths(profile, otherProfiles);
        var plan = new ReverseSyncPlan
        {
            Warnings = [.. validation.Warnings]
        };

        if (validation.IsBlocked)
        {
            plan.BlockedBySafetyCheck = true;
            plan.SafetyErrorMessage = string.Join(" ", validation.Warnings);
            return plan;
        }

        var sourceRoot = PathNormalizer.NormalizeFullPath(profile.SourcePath);
        var destRoot = PathNormalizer.NormalizeFullPath(profile.DestinationPath);

        if (!Directory.Exists(destRoot))
        {
            plan.Warnings.Add("同期先フォルダがまだ存在しないため、反映できるファイルがありません。");
            return plan;
        }

        if (!PathNormalizer.TryResolveRealPath(sourceRoot, out var realSourceRoot) ||
            !PathNormalizer.TryResolveRealPath(destRoot, out var realDestRoot))
        {
            plan.BlockedBySafetyCheck = true;
            plan.SafetyErrorMessage = "同期フォルダの実体パスの検証に失敗しました。";
            return plan;
        }

        var matcher = new ExclusionMatcher(
            profile.ExcludePatterns,
            sourceRoot,
            profile.RespectGitIgnore,
            validation.RelativeDestinationInsideSource);

        if (matcher.HasLoadError)
        {
            plan.BlockedBySafetyCheck = true;
            plan.SafetyErrorMessage = matcher.LoadErrorMessage ?? "除外ルールの読み込みに失敗したため、安全のため逆反映をブロックしました。";
            return plan;
        }

        ScanDestinationForReverseSync(
            destRoot,
            destRoot,
            realDestRoot,
            sourceRoot,
            realSourceRoot,
            profile,
            matcher,
            plan,
            depth: 0,
            ct);

        return plan;
    }

    public Task<ReverseSyncResult> ApplyReverseSyncAsync(
        SyncProfile profile,
        IReadOnlyCollection<string> selectedRelativePaths,
        CancellationToken ct = default)
    {
        var items = selectedRelativePaths
            .Select(p => new ReverseSyncApprovedItem(p))
            .ToList();
        return ApplyReverseSyncAsync(profile, items, otherProfiles: null, ct);
    }

    public async Task<ReverseSyncResult> ApplyReverseSyncAsync(
        SyncProfile profile,
        IReadOnlyCollection<ReverseSyncApprovedItem> approvedItems,
        IEnumerable<SyncProfile>? otherProfiles = null,
        CancellationToken ct = default)
    {
        var result = new ReverseSyncResult();
        var validation = ValidateReverseSyncPaths(profile, otherProfiles);

        if (validation.IsBlocked)
        {
            result.BlockedBySafetyCheck = true;
            result.SafetyErrorMessage = string.Join(" ", validation.Warnings);
            result.Logs.Add(new SyncLogEntry
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Action = SyncLogAction.Error,
                Message = result.SafetyErrorMessage
            });
            return result;
        }

        var requestedMap = new Dictionary<string, ReverseSyncApprovedItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in approvedItems)
        {
            if (PathNormalizer.TryNormalizeSafeRelativePath(item.RelativePath, out var norm) && norm != ".")
            {
                requestedMap[norm] = item with { RelativePath = norm };
            }
            else if (!string.IsNullOrWhiteSpace(item.RelativePath))
            {
                result.SkippedCount++;
                result.Logs.Add(new SyncLogEntry
                {
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                    Action = SyncLogAction.Warning,
                    RelativePath = item.RelativePath,
                    Message = "不正な相対パスのため逆反映をブロックしました"
                });
            }
        }

        if (requestedMap.Count == 0)
        {
            result.Logs.Add(new SyncLogEntry
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Action = SyncLogAction.Info,
                Message = "反映対象のファイルが選択されていません"
            });
            return result;
        }

        // Re-plan fresh from disk so exclusion rules, .gitignore, symlinks, and diffs are re-verified (TOCTOU mitigation)
        var freshPlan = PlanReverseSync(profile, otherProfiles, ct);
        if (freshPlan.BlockedBySafetyCheck)
        {
            result.BlockedBySafetyCheck = true;
            result.SafetyErrorMessage = freshPlan.SafetyErrorMessage;
            result.Logs.Add(new SyncLogEntry
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Action = SyncLogAction.Error,
                Message = freshPlan.SafetyErrorMessage ?? "安全チェックにより逆反映をブロックしました"
            });
            return result;
        }

        var sourceRoot = PathNormalizer.NormalizeFullPath(profile.SourcePath);
        var destRoot = PathNormalizer.NormalizeFullPath(profile.DestinationPath);
        if (!PathNormalizer.TryResolveRealPath(sourceRoot, out var realSourceRoot) ||
            !PathNormalizer.TryResolveRealPath(destRoot, out var realDestRoot))
        {
            result.BlockedBySafetyCheck = true;
            result.SafetyErrorMessage = "同期フォルダの実体パスの検証に失敗したため逆反映をブロックしました。";
            result.Logs.Add(new SyncLogEntry
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Action = SyncLogAction.Error,
                Message = result.SafetyErrorMessage
            });
            return result;
        }

        var skippedFileMap = new Dictionary<string, ReverseSyncSkippedItem>(StringComparer.OrdinalIgnoreCase);
        var skippedDirs = new List<(string NormalizedDir, ReverseSyncSkippedItem Item)>();
        foreach (var skipped in freshPlan.SkippedItems)
        {
            if (skipped.RelativePath.EndsWith('/'))
            {
                var normDir = PathNormalizer.NormalizeRelativePath(skipped.RelativePath);
                if (!string.IsNullOrEmpty(normDir))
                {
                    skippedDirs.Add((normDir, skipped));
                }
            }
            else
            {
                skippedFileMap[skipped.RelativePath] = skipped;
            }
        }

        // Copy matching candidates in deterministic sorted order
        var matchedRequested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in freshPlan.Candidates)
        {
            if (!requestedMap.TryGetValue(candidate.RelativePath, out var approved))
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            matchedRequested.Add(candidate.RelativePath);

            // Preview-to-Apply TOCTOU verification: reject if file content or conflict state mutated after review
            if (!string.IsNullOrEmpty(approved.ExpectedDestinationSha256) &&
                !string.Equals(candidate.DestinationSha256, approved.ExpectedDestinationSha256, StringComparison.OrdinalIgnoreCase))
            {
                result.SkippedCount++;
                result.Logs.Add(new SyncLogEntry
                {
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                    Action = SyncLogAction.Warning,
                    RelativePath = candidate.RelativePath,
                    Message = "プレビュー確認後に同期先ファイルの内容が変更されたため、安全のため反映をスキップしました"
                });
                continue;
            }

            if (approved.ExpectedKind.HasValue && candidate.Kind != approved.ExpectedKind.Value)
            {
                result.SkippedCount++;
                result.Logs.Add(new SyncLogEntry
                {
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                    Action = SyncLogAction.Warning,
                    RelativePath = candidate.RelativePath,
                    Message = "プレビュー確認後に競合状態が変化したため、安全のため反映をスキップしました"
                });
                continue;
            }

            if (approved.ExpectedSourceSha256 is not null &&
                !string.Equals(candidate.SourceSha256, approved.ExpectedSourceSha256, StringComparison.OrdinalIgnoreCase))
            {
                result.SkippedCount++;
                result.Logs.Add(new SyncLogEntry
                {
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                    Action = SyncLogAction.Warning,
                    RelativePath = candidate.RelativePath,
                    Message = "プレビュー確認後に同期元ファイルが更新されたため、上書き防止のため反映をスキップしました"
                });
                continue;
            }

            try
            {
                if (!PathNormalizer.TryCombineUnderRoot(destRoot, candidate.RelativePath, out var destPath) ||
                    !PathNormalizer.TryCombineUnderRoot(sourceRoot, candidate.RelativePath, out var sourcePath))
                {
                    throw new UnauthorizedAccessException("許可されたフォルダ外への不正な相対パスが検出されたためブロックしました。");
                }

                EnsureSafeCopyEndpoints(
                    destRoot,
                    destPath,
                    sourceRoot,
                    sourcePath,
                    readLabel: "同期先",
                    writeLabel: "同期元",
                    requireNoReparseInReadRoot: true);

                await CopyFileAtomicallyWithRetryAsync(
                    destRoot,
                    realDestRoot,
                    destPath,
                    sourceRoot,
                    realSourceRoot,
                    sourcePath,
                    ct,
                    readLabel: "同期先",
                    writeLabel: "同期元",
                    requireNoReparseInReadRoot: true,
                    expectedReadSha256Hex: approved.ExpectedDestinationSha256).ConfigureAwait(false);

                result.CopiedCount++;
                result.AppliedRelativePaths.Add(candidate.RelativePath);
                if (candidate.Kind == ReverseSyncChangeKind.NewInSource)
                {
                    result.NewlyCreatedRelativePaths.Add(candidate.RelativePath);
                }

                result.Logs.Add(new SyncLogEntry
                {
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                    Action = SyncLogAction.PulledBack,
                    RelativePath = candidate.RelativePath,
                    Message = candidate.Kind == ReverseSyncChangeKind.NewInSource
                        ? "同期先から新規ファイルを取り込み"
                        : "同期先の変更を同期元へ反映"
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.ErrorCount++;
                result.Logs.Add(new SyncLogEntry
                {
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                    Action = SyncLogAction.Error,
                    RelativePath = candidate.RelativePath,
                    Message = $"同期元への反映失敗: {ex.Message}"
                });
            }
        }

        // Record any requested paths that were blocked/skipped or already up-to-date
        foreach (var req in requestedMap.Keys)
        {
            if (matchedRequested.Contains(req))
            {
                continue;
            }

            result.SkippedCount++;
            ReverseSyncSkippedItem? skipped = null;
            if (!skippedFileMap.TryGetValue(req, out skipped))
            {
                foreach (var (normDir, dirItem) in skippedDirs)
                {
                    if (PathNormalizer.IsSameOrDescendantRelative(req, normDir))
                    {
                        skipped = dirItem;
                        break;
                    }
                }
            }

            if (skipped is not null)
            {
                result.Logs.Add(new SyncLogEntry
                {
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                    Action = SyncLogAction.Warning,
                    RelativePath = req,
                    Message = $"逆反映をスキップ: {skipped.Reason}"
                });
            }
        }

        result.CompletedAt = DateTimeOffset.Now;

        if (result.CopiedCount == 0 && result.ErrorCount == 0)
        {
            result.Logs.Add(new SyncLogEntry
            {
                ProfileId = profile.Id,
                ProfileName = profile.Name,
                Action = SyncLogAction.Info,
                Message = "同期元へ反映する変更はありませんでした"
            });
        }

        return result;
    }

    private void ScanDestinationForReverseSync(
        string currentDestDir,
        string destRoot,
        string realDestRoot,
        string sourceRoot,
        string realSourceRoot,
        SyncProfile profile,
        ExclusionMatcher matcher,
        ReverseSyncPlan plan,
        int depth,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (depth >= MaxDirectoryDepth)
        {
            var relDir = PathNormalizer.NormalizeRelativePath(Path.GetRelativePath(destRoot, currentDestDir));
            plan.SkippedItems.Add(new ReverseSyncSkippedItem
            {
                RelativePath = string.IsNullOrEmpty(relDir) ? "." : relDir + "/",
                Reason = $"最大ディレクトリ階層（{MaxDirectoryDepth}階層）を超過したため走査を中断"
            });
            return;
        }

        IEnumerable<string> subDirs;
        IEnumerable<string> files;

        try
        {
            subDirs = Directory.EnumerateDirectories(currentDestDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
            files = Directory.EnumerateFiles(currentDestDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            var relDir = PathNormalizer.NormalizeRelativePath(Path.GetRelativePath(destRoot, currentDestDir));
            plan.SkippedItems.Add(new ReverseSyncSkippedItem
            {
                RelativePath = string.IsNullOrEmpty(relDir) ? "." : relDir,
                Reason = $"フォルダの読み取りに失敗: {ex.Message}"
            });
            return;
        }

        foreach (var dirPath in subDirs)
        {
            ct.ThrowIfCancellationRequested();

            var relPath = PathNormalizer.NormalizeRelativePath(Path.GetRelativePath(destRoot, dirPath));
            if (string.IsNullOrEmpty(relPath))
            {
                continue;
            }

            var isReparsePoint = false;
            try
            {
                isReparsePoint = (File.GetAttributes(dirPath) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                isReparsePoint = true;
            }

            if (isReparsePoint)
            {
                plan.SkippedItems.Add(new ReverseSyncSkippedItem
                {
                    RelativePath = relPath + "/",
                    Reason = "シンボリックリンク／ジャンクションのため除外"
                });
                continue;
            }

            if (matcher.IsExcluded(relPath, isDirectory: true, out var matchedRule))
            {
                plan.SkippedItems.Add(new ReverseSyncSkippedItem
                {
                    RelativePath = relPath + "/",
                    Reason = $"除外ルールにより保護 ({matchedRule})"
                });
                continue;
            }

            if (!PathNormalizer.TryCombineUnderRoot(sourceRoot, relPath, out var correspondingSourceDir))
            {
                plan.SkippedItems.Add(new ReverseSyncSkippedItem
                {
                    RelativePath = relPath + "/",
                    Reason = "不正な相対パスのためブロック"
                });
                continue;
            }

            if (File.Exists(correspondingSourceDir))
            {
                plan.SkippedItems.Add(new ReverseSyncSkippedItem
                {
                    RelativePath = relPath + "/",
                    Reason = "同期元に同名のファイルが存在するためスキップ"
                });
                continue;
            }

            var childMatcher = matcher;
            if (Directory.Exists(correspondingSourceDir))
            {
                try
                {
                    if ((File.GetAttributes(correspondingSourceDir) & FileAttributes.ReparsePoint) != 0)
                    {
                        plan.SkippedItems.Add(new ReverseSyncSkippedItem
                        {
                            RelativePath = relPath + "/",
                            Reason = "同期元の対応フォルダがシンボリックリンク／ジャンクションのためスキップ"
                        });
                        continue;
                    }

                    childMatcher = matcher.CreateChildScope(correspondingSourceDir, relPath);
                    if (childMatcher.HasLoadError)
                    {
                        plan.SkippedItems.Add(new ReverseSyncSkippedItem
                        {
                            RelativePath = relPath + "/",
                            Reason = childMatcher.LoadErrorMessage ?? ".gitignore の読み込みエラーのため保護スキップ"
                        });
                        continue;
                    }
                }
                catch
                {
                    plan.SkippedItems.Add(new ReverseSyncSkippedItem
                    {
                        RelativePath = relPath + "/",
                        Reason = "同期元フォルダの属性確認に失敗したためスキップ"
                    });
                    continue;
                }
            }

            ScanDestinationForReverseSync(
                dirPath,
                destRoot,
                realDestRoot,
                sourceRoot,
                realSourceRoot,
                profile,
                childMatcher,
                plan,
                depth + 1,
                ct);
        }

        foreach (var filePath in files)
        {
            ct.ThrowIfCancellationRequested();

            if (filePath.EndsWith(".siftsync.tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relPath = PathNormalizer.NormalizeRelativePath(Path.GetRelativePath(destRoot, filePath));
            if (string.IsNullOrEmpty(relPath))
            {
                continue;
            }

            var fileInfo = new FileInfo(filePath);
            var isUnsafeFile = false;
            try
            {
                isUnsafeFile = (fileInfo.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0 ||
                               NativeFileSafety.IsHardLinkedOrUnsafeFile(filePath);
            }
            catch
            {
                isUnsafeFile = true;
            }

            if (isUnsafeFile)
            {
                plan.SkippedItems.Add(new ReverseSyncSkippedItem
                {
                    RelativePath = relPath,
                    Reason = "シンボリックリンク・ハードリンクまたは特殊ファイルのため除外"
                });
                continue;
            }

            if (matcher.IsExcluded(relPath, isDirectory: false, out var matchedRule))
            {
                plan.SkippedItems.Add(new ReverseSyncSkippedItem
                {
                    RelativePath = relPath,
                    Reason = $"除外ルールにより保護 ({matchedRule})"
                });
                continue;
            }

            if (!PathNormalizer.TryCombineUnderRoot(destRoot, relPath, out _) ||
                !PathNormalizer.TryCombineUnderRoot(sourceRoot, relPath, out var sourceTargetPath))
            {
                plan.SkippedItems.Add(new ReverseSyncSkippedItem
                {
                    RelativePath = relPath,
                    Reason = "不正な相対パスのためブロック"
                });
                continue;
            }

            if (Directory.Exists(sourceTargetPath))
            {
                plan.SkippedItems.Add(new ReverseSyncSkippedItem
                {
                    RelativePath = relPath,
                    Reason = "同期元に同名のフォルダが存在するためスキップ"
                });
                continue;
            }

            try
            {
                EnsureSafeCopyEndpoints(
                    destRoot,
                    filePath,
                    sourceRoot,
                    sourceTargetPath,
                    readLabel: "同期先",
                    writeLabel: "同期元",
                    requireNoReparseInReadRoot: true);

                var destLength = fileInfo.Length;
                var destLastWriteUtc = fileInfo.LastWriteTimeUtc;
                var isSelected = SelectionResolver.IsPathSelected(profile, relPath);
                var isHighRisk = IsHighRiskReverseSyncFile(relPath, out var highRiskReason);

                if (!File.Exists(sourceTargetPath))
                {
                    var destHash = ComputeSha256Hex(realDestRoot, filePath, "同期先", ct);
                    plan.Candidates.Add(new ReverseSyncCandidate
                    {
                        RelativePath = relPath,
                        DestinationFullPath = filePath,
                        SourceFullPath = sourceTargetPath,
                        Kind = ReverseSyncChangeKind.NewInSource,
                        DestinationSizeBytes = destLength,
                        DestinationLastWriteTimeUtc = destLastWriteUtc,
                        DestinationSha256 = destHash,
                        SourceSha256 = null,
                        IsAlreadySelectedInProfile = isSelected,
                        IsHighRiskFile = isHighRisk,
                        HighRiskReason = highRiskReason
                    });
                    continue;
                }

                var status = CompareFileStatus(realDestRoot, fileInfo, realSourceRoot, sourceTargetPath, profile.UseContentHashCheck, ct);
                if (status == FileSyncStatus.Synced)
                {
                    continue;
                }

                var sourceInfo = new FileInfo(sourceTargetPath);
                var sourceLastWriteUtc = sourceInfo.LastWriteTimeUtc;
                var kind = sourceLastWriteUtc > destLastWriteUtc + ExactTimestampTolerance
                    ? ReverseSyncChangeKind.ConflictSourceNewer
                    : ReverseSyncChangeKind.UpdateSource;

                var destSha = ComputeSha256Hex(realDestRoot, filePath, "同期先", ct);
                var srcSha = ComputeSha256Hex(realSourceRoot, sourceTargetPath, "同期元", ct);

                plan.Candidates.Add(new ReverseSyncCandidate
                {
                    RelativePath = relPath,
                    DestinationFullPath = filePath,
                    SourceFullPath = sourceTargetPath,
                    Kind = kind,
                    DestinationSizeBytes = destLength,
                    SourceSizeBytes = sourceInfo.Length,
                    DestinationLastWriteTimeUtc = destLastWriteUtc,
                    SourceLastWriteTimeUtc = sourceLastWriteUtc,
                    DestinationSha256 = destSha,
                    SourceSha256 = srcSha,
                    IsAlreadySelectedInProfile = isSelected,
                    IsHighRiskFile = isHighRisk,
                    HighRiskReason = highRiskReason
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                plan.SkippedItems.Add(new ReverseSyncSkippedItem
                {
                    RelativePath = relPath,
                    Reason = $"比較エラー: {ex.Message}"
                });
            }
        }
    }

    private static bool IsHighRiskReverseSyncFile(string normalizedRelPath, out string? reason)
    {
        reason = null;
        var fileName = Path.GetFileName(normalizedRelPath);

        if (string.Equals(fileName, ".gitignore", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, ".gitattributes", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Git設定ファイル（.gitignore 等の変更は除外ルールに影響する可能性があります）";
            return true;
        }

        if (PathNormalizer.IsSameOrDescendantRelative(normalizedRelPath, ".vscode") ||
            PathNormalizer.IsSameOrDescendantRelative(normalizedRelPath, ".github/workflows"))
        {
            reason = "IDE／ワークフロー自動実行設定ファイル";
            return true;
        }

        var ext = Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(ext) && HighRiskReverseSyncExtensions.Contains(ext))
        {
            reason = $"実行可能ファイルまたはスクリプト ({ext})";
            return true;
        }

        return false;
    }

    private static void EnsureSafeCopyEndpoints(
        string readRoot,
        string readPath,
        string writeRoot,
        string writePath,
        string readLabel = "同期元",
        string writeLabel = "同期先",
        bool requireNoReparseInReadRoot = false)
    {
        if (!PathNormalizer.IsSubPathOf(readPath, readRoot))
        {
            throw new UnauthorizedAccessException($"{readLabel}フォルダ外のパスが検出されたためブロックしました。");
        }

        if (requireNoReparseInReadRoot && PathNormalizer.HasReparsePointInPathOrAncestors(readRoot))
        {
            throw new UnauthorizedAccessException($"{readLabel}ルートにシンボリックリンク／ジャンクションが検出されたためブロックしました。");
        }

        if (PathNormalizer.HasReparsePointInRelativeAncestors(readRoot, readPath))
        {
            throw new UnauthorizedAccessException($"{readLabel}パスにシンボリックリンク／ジャンクションが含まれるためブロックしました。");
        }

        if (File.Exists(readPath))
        {
            var attrs = File.GetAttributes(readPath);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            {
                throw new UnauthorizedAccessException("シンボリックリンクまたは特殊ファイルはセキュリティ保護のためコピーできません。");
            }
        }

        EnsureSafeDestinationTarget(writeRoot, writePath, allowReparsePointFile: false, writeLabel);
    }

    private static void EnsureSafeDestinationTarget(
        string writeRoot,
        string targetPath,
        bool allowReparsePointFile,
        string targetLabel = "同期先")
    {
        if (!PathNormalizer.IsSubPathOf(targetPath, writeRoot))
        {
            throw new UnauthorizedAccessException($"{targetLabel}フォルダ外への書き込み／削除が検出されたためブロックしました。");
        }

        if (PathNormalizer.HasReparsePointInPathOrAncestors(writeRoot))
        {
            throw new UnauthorizedAccessException($"{targetLabel}ルートにシンボリックリンク／ジャンクションが検出されたためブロックしました。");
        }

        if (PathNormalizer.HasReparsePointInRelativeAncestors(writeRoot, targetPath))
        {
            throw new UnauthorizedAccessException($"{targetLabel}パスにシンボリックリンク／ジャンクションが含まれるためブロックしました。");
        }

        if (!allowReparsePointFile && (File.Exists(targetPath) || Directory.Exists(targetPath)))
        {
            var attrs = File.GetAttributes(targetPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException($"{targetLabel}にシンボリックリンクが存在するため操作をブロックしました。");
            }
        }
    }

    private List<FileTreeNode> ScanDirectory(
        string currentDir,
        string sourceRoot,
        string realSourceRoot,
        string destRoot,
        string realDestRoot,
        SyncProfile profile,
        ExclusionMatcher matcher,
        HashSet<string> selectedRelativeFiles,
        SyncSummary summary,
        int depth,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var nodes = new List<FileTreeNode>();

        if (depth >= MaxDirectoryDepth)
        {
            var depthWarning = $"最大ディレクトリ階層（{MaxDirectoryDepth}階層）を超過したフォルダがあるため走査を中断しました。";
            if (!summary.SafetyWarnings.Contains(depthWarning))
            {
                summary.SafetyWarnings.Add(depthWarning);
            }
            summary.ErrorFiles++;
            return nodes;
        }

        IEnumerable<string> subDirs;
        IEnumerable<string> files;

        try
        {
            subDirs = Directory.EnumerateDirectories(currentDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
            files = Directory.EnumerateFiles(currentDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return nodes;
        }

        foreach (var dirPath in subDirs)
        {
            ct.ThrowIfCancellationRequested();

            var dirInfo = new DirectoryInfo(dirPath);
            var relPath = PathNormalizer.NormalizeRelativePath(Path.GetRelativePath(sourceRoot, dirPath));
            if (string.IsNullOrEmpty(relPath))
            {
                continue;
            }

            var isExcluded = matcher.IsExcluded(relPath, isDirectory: true, out var matchedRule);
            var isReparsePoint = false;
            try
            {
                isReparsePoint = (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                isReparsePoint = true;
            }

            var lastWriteUtc = DateTimeOffset.MinValue;
            if (!isExcluded && !isReparsePoint)
            {
                try
                {
                    lastWriteUtc = dirInfo.LastWriteTimeUtc;
                }
                catch
                {
                    // Ignore unreadable timestamp
                }
            }

            var dirNode = new FileTreeNode
            {
                Name = dirInfo.Name,
                RelativePath = relPath,
                FullPath = dirPath,
                IsDirectory = true,
                LastWriteTimeUtc = lastWriteUtc,
                IsExcludedByRule = isExcluded,
                MatchedExclusionRule = matchedRule
            };

            if (isExcluded)
            {
                dirNode.IsChecked = false;
                dirNode.Status = FileSyncStatus.Excluded;
            }
            else if (isReparsePoint)
            {
                dirNode.IsExcludedByRule = true;
                dirNode.MatchedExclusionRule = "シンボリックリンク／ジャンクション（セキュリティ保護のため自動除外）";
                dirNode.IsChecked = false;
                dirNode.Status = FileSyncStatus.Excluded;
            }
            else
            {
                var childMatcher = matcher.CreateChildScope(dirPath, relPath);
                if (childMatcher.HasLoadError)
                {
                    // Fail closed: never scan or sync a directory whose .gitignore failed to load
                    dirNode.IsChecked = false;
                    dirNode.Status = FileSyncStatus.Error;
                    dirNode.ErrorMessage = childMatcher.LoadErrorMessage ?? ".gitignore の読み込みに失敗しました。";
                    dirNode.ErrorFileCount = 1;
                    summary.ErrorFiles++;
                }
                else
                {
                    dirNode.Children = ScanDirectory(
                        dirPath,
                        sourceRoot,
                        realSourceRoot,
                        destRoot,
                        realDestRoot,
                        profile,
                        childMatcher,
                        selectedRelativeFiles,
                        summary,
                        depth + 1,
                        ct);

                    RollUpDirectoryNode(dirNode, profile);
                }
            }

            nodes.Add(dirNode);
        }

        foreach (var filePath in files)
        {
            ct.ThrowIfCancellationRequested();

            // Skip any in-flight temp files from reverse sync
            if (filePath.EndsWith(".siftsync.tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var fileInfo = new FileInfo(filePath);
            var relPath = PathNormalizer.NormalizeRelativePath(Path.GetRelativePath(sourceRoot, filePath));
            if (string.IsNullOrEmpty(relPath))
            {
                continue;
            }

            summary.TotalSourceFiles++;

            var isReparsePoint = false;
            var isHardLinked = false;
            try
            {
                isReparsePoint = (fileInfo.Attributes & FileAttributes.ReparsePoint) != 0;
                if (!isReparsePoint)
                {
                    isHardLinked = NativeFileSafety.IsHardLinkedOrUnsafeFile(filePath);
                }
            }
            catch
            {
                isReparsePoint = true;
            }

            var isExcluded = matcher.IsExcluded(relPath, isDirectory: false, out var matchedRule);
            if (!isExcluded && isReparsePoint)
            {
                isExcluded = true;
                matchedRule = "シンボリックリンクファイル（セキュリティ保護のため自動除外）";
            }
            else if (!isExcluded && isHardLinked)
            {
                isExcluded = true;
                matchedRule = "ハードリンクまたは特殊ファイル（セキュリティ保護のため自動除外）";
            }

            long sizeBytes = 0;
            var lastWriteUtc = DateTimeOffset.MinValue;
            if (!isExcluded && !isReparsePoint && !isHardLinked)
            {
                try
                {
                    if (fileInfo.Exists)
                    {
                        sizeBytes = fileInfo.Length;
                        lastWriteUtc = fileInfo.LastWriteTimeUtc;
                    }
                }
                catch
                {
                    // Handled during status comparison if selected
                }
            }

            var fileNode = new FileTreeNode
            {
                Name = fileInfo.Name,
                RelativePath = relPath,
                FullPath = filePath,
                IsDirectory = false,
                SizeBytes = sizeBytes,
                LastWriteTimeUtc = lastWriteUtc,
                IsExcludedByRule = isExcluded,
                MatchedExclusionRule = matchedRule
            };

            if (isExcluded)
            {
                fileNode.IsChecked = false;
                fileNode.Status = FileSyncStatus.Excluded;
                fileNode.ExcludedFileCount = 1;
                summary.ExcludedFiles++;
            }
            else
            {
                var isSelected = SelectionResolver.IsPathSelected(profile, relPath);
                fileNode.IsChecked = isSelected;

                if (!isSelected)
                {
                    fileNode.Status = FileSyncStatus.Unselected;
                }
                else
                {
                    selectedRelativeFiles.Add(relPath);
                    fileNode.SelectedFileCount = 1;
                    summary.SelectedFiles++;
                    summary.SelectedTotalBytes += fileNode.SizeBytes;

                    try
                    {
                        if (!PathNormalizer.TryCombineUnderRoot(destRoot, relPath, out var targetPath))
                        {
                            throw new UnauthorizedAccessException("同期先フォルダ外の不正な相対パスが検出されました。");
                        }

                        // Guard against junction/symlink directories in destination before reading/comparing
                        EnsureSafeDestinationTarget(destRoot, targetPath, allowReparsePointFile: false);

                        var status = CompareFileStatus(realSourceRoot, fileInfo, realDestRoot, targetPath, profile.UseContentHashCheck, ct);
                        fileNode.Status = status;

                        switch (status)
                        {
                            case FileSyncStatus.Synced:
                                fileNode.SyncedFileCount = 1;
                                summary.SyncedFiles++;
                                break;
                            case FileSyncStatus.MissingInTarget:
                                fileNode.PendingFileCount = 1;
                                summary.MissingInTargetFiles++;
                                break;
                            case FileSyncStatus.OutOfSync:
                                fileNode.PendingFileCount = 1;
                                summary.OutOfSyncFiles++;
                                break;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        fileNode.Status = FileSyncStatus.Error;
                        fileNode.ErrorMessage = ex.Message;
                        fileNode.ErrorFileCount = 1;
                        summary.ErrorFiles++;
                    }
                }
            }

            nodes.Add(fileNode);
        }

        return nodes;
    }

    private static void RollUpDirectoryNode(FileTreeNode dirNode, SyncProfile profile)
    {
        var anyChecked = false;
        var anyUnchecked = false;
        var anyIndeterminate = false;
        var nonExcludedChildrenCount = 0;

        foreach (var child in dirNode.Children)
        {
            dirNode.SelectedFileCount += child.SelectedFileCount;
            dirNode.SyncedFileCount += child.SyncedFileCount;
            dirNode.PendingFileCount += child.PendingFileCount;
            dirNode.ExcludedFileCount += child.ExcludedFileCount;
            dirNode.ErrorFileCount += child.ErrorFileCount;
            dirNode.SizeBytes += child.SizeBytes;

            if (child.IsExcludedByRule)
            {
                continue;
            }

            nonExcludedChildrenCount++;
            if (child.IsChecked == true)
            {
                anyChecked = true;
            }
            else if (child.IsChecked == false)
            {
                anyUnchecked = true;
            }
            else
            {
                anyIndeterminate = true;
            }
        }

        if (nonExcludedChildrenCount == 0)
        {
            dirNode.IsChecked = SelectionResolver.IsPathSelected(profile, dirNode.RelativePath);
        }
        else if (anyIndeterminate || (anyChecked && anyUnchecked))
        {
            dirNode.IsChecked = null;
        }
        else if (anyChecked)
        {
            dirNode.IsChecked = true;
        }
        else
        {
            dirNode.IsChecked = false;
        }

        if (dirNode.ErrorFileCount > 0)
        {
            dirNode.Status = FileSyncStatus.Error;
        }
        else if (dirNode.PendingFileCount > 0)
        {
            dirNode.Status = FileSyncStatus.OutOfSync;
        }
        else if (dirNode.SelectedFileCount > 0 && dirNode.SyncedFileCount == dirNode.SelectedFileCount)
        {
            dirNode.Status = FileSyncStatus.Synced;
        }
        else
        {
            dirNode.Status = FileSyncStatus.Unselected;
        }
    }

    private static FileSyncStatus CompareFileStatus(
        string realSourceRoot,
        FileInfo sourceInfo,
        string realTargetRoot,
        string targetPath,
        bool useContentHashCheck,
        CancellationToken ct)
    {
        if (!File.Exists(targetPath))
        {
            return FileSyncStatus.MissingInTarget;
        }

        var targetInfo = new FileInfo(targetPath);
        if ((targetInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException("同期先にシンボリックリンクが存在します。");
        }

        if (sourceInfo.Length != targetInfo.Length)
        {
            return FileSyncStatus.OutOfSync;
        }

        var timeDiff = (sourceInfo.LastWriteTimeUtc - targetInfo.LastWriteTimeUtc).Duration();

        // Fast path: exact timestamp match (CopyFileAtomically preserves source LastWriteTimeUtc)
        if (timeDiff <= ExactTimestampTolerance)
        {
            return FileSyncStatus.Synced;
        }

        // If timestamps differ at all (including rapid edits within 2s with same byte length),
        // verify content via SHA-256 when hash check is enabled.
        if (useContentHashCheck)
        {
            return AreFileContentsIdentical(realSourceRoot, sourceInfo.FullName, realTargetRoot, targetPath, ct)
                ? FileSyncStatus.Synced
                : FileSyncStatus.OutOfSync;
        }

        // When hash check is disabled, fall back to FAT/NTFS 2-second tolerance
        return timeDiff <= TimestampFallbackTolerance
            ? FileSyncStatus.Synced
            : FileSyncStatus.OutOfSync;
    }

    private static bool AreFileContentsIdentical(
        string realRootA,
        string pathA,
        string realRootB,
        string pathB,
        CancellationToken ct)
    {
        var hashA = ComputeSha256(realRootA, pathA, "読み取り元", ct);
        var hashB = ComputeSha256(realRootB, pathB, "比較先", ct);
        return CryptographicOperations.FixedTimeEquals(hashA, hashB);
    }

    private static string ComputeSha256Hex(string realRoot, string path, string label, CancellationToken ct)
    {
        return Convert.ToHexString(ComputeSha256(realRoot, path, label, ct));
    }

    private static byte[] ComputeSha256(string realRoot, string path, string label, CancellationToken ct)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException("シンボリックリンクの読み取りをブロックしました。");
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, StreamBufferSize);
        // Handle-based verification mitigates TOCTOU symlink/junction swaps and hard-link smuggling
        NativeFileSafety.VerifySafeReadHandle(stream.SafeFileHandle, realRoot, label);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[StreamBufferSize];
        int bytesRead;
        while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            hasher.AppendData(buffer, 0, bytesRead);
        }

        return hasher.GetHashAndReset();
    }

    private static void ScanDestinationOrphans(
        string currentDir,
        string destRoot,
        HashSet<string> selectedRelativeFiles,
        SyncSummary summary,
        int depth,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (depth >= MaxDirectoryDepth)
        {
            return;
        }

        IEnumerable<string> subDirs;
        IEnumerable<string> files;

        try
        {
            subDirs = Directory.EnumerateDirectories(currentDir);
            files = Directory.EnumerateFiles(currentDir);
        }
        catch
        {
            return;
        }

        foreach (var filePath in files)
        {
            ct.ThrowIfCancellationRequested();
            // Skip our own in-flight temp files if any exist
            if (filePath.EndsWith(".siftsync.tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rel = PathNormalizer.NormalizeRelativePath(Path.GetRelativePath(destRoot, filePath));
            if (string.IsNullOrEmpty(rel))
            {
                continue;
            }

            if (!selectedRelativeFiles.Contains(rel))
            {
                summary.OrphanFilesInTarget++;
                summary.OrphanRelativePaths.Add(rel);
            }
        }

        foreach (var dirPath in subDirs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var dirInfo = new DirectoryInfo(dirPath);
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }
            }
            catch
            {
                continue;
            }

            ScanDestinationOrphans(dirPath, destRoot, selectedRelativeFiles, summary, depth + 1, ct);
        }
    }

    private static void CollectFilesToCopy(IEnumerable<FileTreeNode> nodes, List<FileTreeNode> filesToCopy)
    {
        foreach (var node in nodes)
        {
            if (node.IsExcludedByRule)
            {
                continue;
            }

            if (node.IsDirectory)
            {
                CollectFilesToCopy(node.Children, filesToCopy);
            }
            else if (node.IsChecked == true &&
                     (node.Status == FileSyncStatus.MissingInTarget || node.Status == FileSyncStatus.OutOfSync))
            {
                filesToCopy.Add(node);
            }
        }
    }

    private static async Task CopyFileAtomicallyWithRetryAsync(
        string readRoot,
        string realReadRoot,
        string readPath,
        string writeRoot,
        string realWriteRoot,
        string targetPath,
        CancellationToken ct,
        string readLabel = "同期元",
        string writeLabel = "同期先",
        bool requireNoReparseInReadRoot = false,
        string? expectedReadSha256Hex = null)
    {
        var targetDir = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrEmpty(targetDir))
        {
            throw new IOException($"Invalid target path: {targetPath}");
        }

        byte[]? expectedHashBytes = !string.IsNullOrEmpty(expectedReadSha256Hex)
            ? Convert.FromHexString(expectedReadSha256Hex)
            : null;

        Exception? lastError = null;
        for (var attempt = 0; attempt < CopyRetryCount; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            // Re-verify endpoints on every retry attempt (TOCTOU mitigation)
            EnsureSafeCopyEndpoints(readRoot, readPath, writeRoot, targetPath, readLabel, writeLabel, requireNoReparseInReadRoot);

            Directory.CreateDirectory(targetDir);

            // Short temp filename in target directory avoids MAX_PATH overflow
            var tempPath = Path.Combine(targetDir, $".{Guid.NewGuid().ToString("N")[..12]}.siftsync.tmp");
            try
            {
                DateTime sourceLastWriteUtc;

                await using (var sourceStream = new FileStream(
                    readPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, StreamBufferSize, useAsync: true))
                {
                    // Handle-based verification eliminates symlink/junction swap and hard-link TOCTOU
                    NativeFileSafety.VerifySafeReadHandle(sourceStream.SafeFileHandle, realReadRoot, readLabel);

                    // Capture timestamp from the exact verified handle BEFORE reading
                    sourceLastWriteUtc = File.GetLastWriteTimeUtc(sourceStream.SafeFileHandle);

                    await using var targetStream = new FileStream(
                        tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamBufferSize, useAsync: true);

                    // Verify newly created temp file actually resides under realWriteRoot
                    NativeFileSafety.VerifySafeWriteHandle(targetStream.SafeFileHandle, realWriteRoot, writeLabel);

                    if (expectedHashBytes is not null)
                    {
                        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var buffer = new byte[StreamBufferSize];
                        int bytesRead;
                        while ((bytesRead = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                        {
                            hasher.AppendData(buffer, 0, bytesRead);
                            await targetStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                        }

                        var copiedHash = hasher.GetHashAndReset();
                        if (!CryptographicOperations.FixedTimeEquals(copiedHash, expectedHashBytes))
                        {
                            throw new UnauthorizedAccessException("コピー中にファイル内容が承認時のハッシュと一致しなくなったため反映をブロックしました。");
                        }
                    }
                    else
                    {
                        await sourceStream.CopyToAsync(targetStream, ct).ConfigureAwait(false);
                    }
                }

                File.SetLastWriteTimeUtc(tempPath, sourceLastWriteUtc);

                // Final safety re-check right before modifying attributes / moving into target
                EnsureSafeDestinationTarget(writeRoot, targetPath, allowReparsePointFile: false, writeLabel);

                // Clear ReadOnly via handle opened with FILE_FLAG_OPEN_REPARSE_POINT (never follows symlinks or mutates hardlinks)
                NativeFileSafety.VerifyAndClearReadOnlyByHandleIfExists(realWriteRoot, targetPath, writeLabel);

                File.Move(tempPath, targetPath, overwrite: true);
                return;
            }
            catch (IOException ex)
            {
                TryDeleteQuietly(tempPath);
                lastError = ex;
                if (attempt + 1 < CopyRetryCount)
                {
                    await Task.Delay(CopyRetryDelayMs * (attempt + 1), ct).ConfigureAwait(false);
                }
            }
            catch
            {
                TryDeleteQuietly(tempPath);
                throw;
            }
        }

        throw lastError ?? new IOException($"Failed to copy {readPath}");
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private static async Task DeleteFileWithRetryAsync(
        string destRoot,
        string realDestRoot,
        string targetPath,
        CancellationToken ct)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < CopyRetryCount; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Re-verify destination safety on every retry attempt (TOCTOU mitigation)
                EnsureSafeDestinationTarget(destRoot, targetPath, allowReparsePointFile: false);

                if (!File.Exists(targetPath))
                {
                    return;
                }

                // Handle-based reparse/containment check and safe ReadOnly clearance
                NativeFileSafety.VerifyAndClearReadOnlyByHandleIfExists(realDestRoot, targetPath, "同期先");

                File.Delete(targetPath);
                return;
            }
            catch (IOException ex)
            {
                lastError = ex;
                if (attempt + 1 < CopyRetryCount)
                {
                    await Task.Delay(CopyRetryDelayMs * (attempt + 1), ct).ConfigureAwait(false);
                }
            }
        }

        throw lastError ?? new IOException($"Failed to delete {targetPath}");
    }

    private static void PruneEmptyDirectories(string rootDir, int depth, CancellationToken ct)
    {
        if (depth >= MaxDirectoryDepth || !Directory.Exists(rootDir))
        {
            return;
        }

        List<string> subDirs;
        try
        {
            subDirs = Directory.EnumerateDirectories(rootDir).ToList();
        }
        catch
        {
            return;
        }

        foreach (var subDir in subDirs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var dirInfo = new DirectoryInfo(subDir);
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }
            }
            catch
            {
                continue;
            }

            PruneEmptyDirectories(subDir, depth + 1, ct);

            try
            {
                // Re-verify not a reparse point right before deletion
                if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (!Directory.EnumerateFileSystemEntries(subDir).Any())
                {
                    Directory.Delete(subDir, recursive: false);
                }
            }
            catch
            {
                // Ignore transient errors pruning empty directories
            }
        }
    }

    private static void PruneEmptyAncestorsUpToRoot(string destRoot, string scopedDestPath, CancellationToken ct)
    {
        var current = Directory.Exists(scopedDestPath)
            ? scopedDestPath
            : Path.GetDirectoryName(scopedDestPath);

        var depth = 0;
        while (!string.IsNullOrEmpty(current) &&
               depth < MaxDirectoryDepth &&
               PathNormalizer.IsSubPathOf(current, destRoot))
        {
            ct.ThrowIfCancellationRequested();

            if (!Directory.Exists(current) || PathNormalizer.HasReparsePointInPathOrAncestors(current))
            {
                break;
            }

            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    break;
                }

                if (Directory.EnumerateFileSystemEntries(current).Any())
                {
                    break;
                }

                Directory.Delete(current, recursive: false);
            }
            catch
            {
                break;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
            depth++;
        }
    }
}
