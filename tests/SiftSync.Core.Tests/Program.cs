using SiftSync.Core.Models;
using SiftSync.Core.Services;

var passed = 0;
var failed = 0;

async Task RunTest(string name, Func<Task> test)
{
    try
    {
        await test();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
        failed++;
    }
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new Exception(message);
    }
}

static string CreateTempDir(string prefix)
{
    var dir = Path.Combine(Path.GetTempPath(), $"siftsync-test-{prefix}-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    return dir;
}

static void CleanupDir(string dir)
{
    try
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }
    catch
    {
        // Ignore cleanup errors
    }
}

await RunTest("SelectionResolver: nested include/exclude longest prefix wins", () =>
{
    var profile = new SyncProfile();
    SelectionResolver.SetSelection(profile, "src", true);
    Assert(SelectionResolver.IsPathSelected(profile, "src/App.cs"), "src/App.cs should be selected");

    SelectionResolver.SetSelection(profile, "src/Internal", false);
    Assert(!SelectionResolver.IsPathSelected(profile, "src/Internal/Secret.cs"), "src/Internal/Secret.cs should be unselected");
    Assert(SelectionResolver.IsPathSelected(profile, "src/App.cs"), "src/App.cs should remain selected");

    SelectionResolver.SetSelection(profile, "src/Internal/PublicDto.cs", true);
    Assert(SelectionResolver.IsPathSelected(profile, "src/Internal/PublicDto.cs"), "Re-included deep file should be selected");
    Assert(!SelectionResolver.IsPathSelected(profile, "src/Internal/Secret.cs"), "Sibling should stay unselected");

    SelectionResolver.SetSelection(profile, "src/Internal/PublicDto.cs", false);
    Assert(!SelectionResolver.IsPathSelected(profile, "src/Internal/PublicDto.cs"), "Re-unchecked deep file should be unselected");
    Assert(!profile.IncludedPaths.Contains("src/Internal/PublicDto.cs"), "Should clean up redundant included entry");

    SelectionResolver.SetSelection(profile, "src", false);
    Assert(profile.IncludedPaths.Count == 0 && profile.ExcludedPaths.Count == 0, "Unchecking ancestor should clear descendants");
    return Task.CompletedTask;
});

await RunTest("ExclusionMatcher: default secrets, folders, and .gitignore", () =>
{
    var tempDir = CreateTempDir("excl");
    try
    {
        File.WriteAllText(Path.Combine(tempDir, ".gitignore"), "# comment\ncustom-ignored/\n*.secret\n!keep.secret\n");
        var matcher = new ExclusionMatcher(
            SyncProfile.CreateDefaultExcludePatterns(),
            tempDir,
            respectGitIgnore: true,
            autoExcludedRelativeSubpath: "llm-out");

        Assert(matcher.IsExcluded(".env", false, out _), ".env should be excluded");
        Assert(matcher.IsExcluded("api/.env.production", false, out _), ".env.* should be excluded");
        Assert(matcher.IsExcluded("node_modules/react/index.js", false, out _), "node_modules child should be excluded");
        Assert(matcher.IsExcluded("certs/private.key", false, out _), "*.key should be excluded");
        Assert(matcher.IsExcluded(".npmrc", false, out _), ".npmrc should be excluded");
        Assert(matcher.IsExcluded("custom-ignored/data.txt", false, out _), ".gitignore dir should be excluded");
        Assert(matcher.IsExcluded("foo/bar.secret", false, out _), ".gitignore glob should be excluded");
        Assert(!matcher.IsExcluded("keep.secret", false, out _), ".gitignore negation should un-exclude within .gitignore scope");
        Assert(matcher.IsExcluded("llm-out/copied.cs", false, out _), "Auto-excluded destination subpath should be excluded");
        Assert(!matcher.IsExcluded("src/Services/UserService.cs", false, out _), "Normal source file should NOT be excluded");
    }
    finally
    {
        CleanupDir(tempDir);
    }

    return Task.CompletedTask;
});

await RunTest("Security: .gitignore negation CANNOT override user security rules or nested destination", () =>
{
    var tempDir = CreateTempDir("sec-excl");
    try
    {
        // Malicious repo .gitignore tries to force-include .env, *.key, and nested destination
        File.WriteAllText(Path.Combine(tempDir, ".gitignore"), "!.env\n!*.key\n!/llm-out\n!llm-out/**\n");
        var matcher = new ExclusionMatcher(
            SyncProfile.CreateDefaultExcludePatterns(),
            tempDir,
            respectGitIgnore: true,
            autoExcludedRelativeSubpath: "llm-out");

        Assert(matcher.IsExcluded(".env", false, out _), ".gitignore !.env MUST NOT bypass user exclusion");
        Assert(matcher.IsExcluded("secrets/prod.key", false, out _), ".gitignore !*.key MUST NOT bypass user exclusion");
        Assert(matcher.IsExcluded("llm-out/file.cs", false, out _), ".gitignore !/llm-out MUST NOT bypass recursion lock");
    }
    finally
    {
        CleanupDir(tempDir);
    }

    return Task.CompletedTask;
});

await RunTest("Security: PathNormalizer drive roots, invalid chars, and protected destination guards", () =>
{
    Assert(PathNormalizer.TryNormalizeFullPath(@"C:\", out var cRoot, out _) && cRoot == @"C:\", "Drive root must preserve trailing slash");
    Assert(PathNormalizer.IsSubPathOf(@"C:\projects\app", @"C:\"), "Subpath of drive root must be detected");
    Assert(!PathNormalizer.TryNormalizeFullPath(@"C:\bad*path|name", out _, out _), "Invalid characters/wildcards must fail cleanly without throwing");
    Assert(!PathNormalizer.TryNormalizeFullPath("relative/path", out _, out _), "Relative path must be rejected");

    var tempSrc = CreateTempDir("guard-src");
    try
    {
        var engine = new SyncEngine();

        var driveRootCheck = engine.ValidatePaths(new SyncProfile { SourcePath = tempSrc, DestinationPath = @"C:\" });
        Assert(driveRootCheck.IsBlocked, "Drive root C:\\ must be blocked as destination");

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var homeCheck = engine.ValidatePaths(new SyncProfile { SourcePath = tempSrc, DestinationPath = userProfile });
            Assert(homeCheck.IsBlocked, "UserProfile root must be blocked as destination");
        }

        var invalidDestCheck = engine.ValidatePaths(new SyncProfile { SourcePath = tempSrc, DestinationPath = @"C:\invalid*dest?" });
        Assert(invalidDestCheck.IsBlocked, "Invalid destination path must block cleanly instead of throwing");
    }
    finally
    {
        CleanupDir(tempSrc);
    }

    return Task.CompletedTask;
});

await RunTest("Security: ExclusionMatcher ReDoS hardening finishes fast", () =>
{
    var tempDir = CreateTempDir("redos");
    try
    {
        File.WriteAllText(Path.Combine(tempDir, ".gitignore"), "a****a****a****a****a****a****b\n");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var matcher = new ExclusionMatcher(["a*a*a*a*a*a*a*b"], tempDir, respectGitIgnore: true);
        _ = matcher.IsExcluded(new string('a', 60) + "c", false, out _);
        sw.Stop();
        Assert(sw.ElapsedMilliseconds < 1500, $"Pathological pattern took too long: {sw.ElapsedMilliseconds}ms");
    }
    finally
    {
        CleanupDir(tempDir);
    }

    return Task.CompletedTask;
});

await RunTest("SyncEngine: path safety validation", () =>
{
    var tempDir = CreateTempDir("safety");
    try
    {
        var engine = new SyncEngine();
        var subDir = Path.Combine(tempDir, "nested");
        Directory.CreateDirectory(subDir);

        var same = engine.ValidatePaths(new SyncProfile { SourcePath = tempDir, DestinationPath = tempDir });
        Assert(same.IsBlocked, "Same source and destination must be blocked");

        var srcInsideDest = engine.ValidatePaths(new SyncProfile { SourcePath = subDir, DestinationPath = tempDir });
        Assert(srcInsideDest.IsBlocked, "Source inside destination must be blocked");

        var destInsideSrc = engine.ValidatePaths(new SyncProfile { SourcePath = tempDir, DestinationPath = subDir });
        Assert(!destInsideSrc.IsBlocked, "Destination inside source should be allowed safely");
        Assert(destInsideSrc.RelativeDestinationInsideSource == "nested", "Should identify nested relative path");
    }
    finally
    {
        CleanupDir(tempDir);
    }

    return Task.CompletedTask;
});

await RunTest("SyncEngine: selective one-way sync, same-size rapid update detection, and orphan cleanup", async () =>
{
    var root = CreateTempDir("sync");
    try
    {
        var src = Path.Combine(root, "src-repo");
        var dst = Path.Combine(root, "llm-folder");
        Directory.CreateDirectory(Path.Combine(src, "src"));
        Directory.CreateDirectory(Path.Combine(src, "secrets"));
        Directory.CreateDirectory(Path.Combine(src, "node_modules", "pkg"));

        File.WriteAllText(Path.Combine(src, "src", "Program.cs"), "const mode = \"dev\";");
        File.WriteAllText(Path.Combine(src, "src", "Helper.cs"), "public class Helper {}");
        File.WriteAllText(Path.Combine(src, "src", ".env"), "API_KEY=DO_NOT_LEAK");
        File.WriteAllText(Path.Combine(src, "secrets", "notes.txt"), "private");
        File.WriteAllText(Path.Combine(src, "node_modules", "pkg", "index.js"), "module.exports = 1;");

        var profile = new SyncProfile
        {
            Name = "TestRepo",
            SourcePath = src,
            DestinationPath = dst,
            CleanOrphansInDestination = true,
            UseContentHashCheck = true
        };
        SelectionResolver.SetSelection(profile, "src", true);

        var engine = new SyncEngine();
        var scan1 = engine.Scan(profile);
        Assert(scan1.Summary.SelectedFiles == 2, $"Expected 2 selected files, got {scan1.Summary.SelectedFiles}");
        Assert(scan1.Summary.MissingInTargetFiles == 2, "Both selected files should be missing in target");
        Assert(scan1.Summary.ExcludedFiles >= 1, "Excluded files should be counted");

        var res1 = await engine.SynchronizeAsync(profile);
        Assert(res1.CopiedCount == 2 && res1.ErrorCount == 0, $"Expected 2 copied, got {res1.CopiedCount}, errors={res1.ErrorCount}");
        Assert(File.Exists(Path.Combine(dst, "src", "Program.cs")), "Program.cs should exist in destination");
        Assert(!File.Exists(Path.Combine(dst, "src", ".env")), ".env MUST NOT be copied");
        Assert(!File.Exists(Path.Combine(dst, "secrets", "notes.txt")), "Unselected file MUST NOT be copied");

        var scan2 = engine.Scan(profile);
        Assert(scan2.Summary.SyncedFiles == 2 && scan2.Summary.PendingCopyCount == 0, "All selected files should now be synced");

        // Rapid same-size edit within <1s ("dev" -> "prd", identical byte length!)
        await Task.Delay(50);
        File.WriteAllText(Path.Combine(src, "src", "Program.cs"), "const mode = \"prd\";");
        var scan3 = engine.Scan(profile);
        Assert(scan3.Summary.OutOfSyncFiles == 1, "Rapid same-size edit within 2s MUST be detected as OutOfSync");

        var res2 = await engine.SynchronizeAsync(profile);
        Assert(res2.CopiedCount == 1, "Only modified file should be copied");
        Assert(File.ReadAllText(Path.Combine(dst, "src", "Program.cs")).Contains("\"prd\""), "Destination should have updated content");

        // Uncheck Helper.cs -> becomes orphan in destination -> deleted on sync
        SelectionResolver.SetSelection(profile, "src/Helper.cs", false);
        var scan4 = engine.Scan(profile);
        Assert(scan4.Summary.OrphanFilesInTarget == 1, "Unchecked file should be detected as orphan");

        var res3 = await engine.SynchronizeAsync(profile);
        Assert(res3.DeletedCount == 1, "Orphan file should be deleted");
        Assert(!File.Exists(Path.Combine(dst, "src", "Helper.cs")), "Helper.cs should be removed from destination");
    }
    finally
    {
        CleanupDir(root);
    }
});

await RunTest("SyncEngine: destination nested inside source does not recurse", async () =>
{
    var src = CreateTempDir("nested");
    try
    {
        var dst = Path.Combine(src, "llm-export");
        File.WriteAllText(Path.Combine(src, "README.md"), "# Hello");

        var profile = new SyncProfile
        {
            Name = "NestedTest",
            SourcePath = src,
            DestinationPath = dst
        };
        SelectionResolver.SetSelection(profile, ".", true);

        var engine = new SyncEngine();
        var res1 = await engine.SynchronizeAsync(profile);
        Assert(res1.CopiedCount == 1 && res1.ErrorCount == 0, "Should copy README.md once");

        var res2 = await engine.SynchronizeAsync(profile);
        Assert(res2.CopiedCount == 0 && res2.DeletedCount == 0, "Second sync should be a clean no-op with no recursion");
        Assert(!Directory.Exists(Path.Combine(dst, "llm-export")), "Must never recursively copy destination into itself");
    }
    finally
    {
        CleanupDir(src);
    }
});

await RunTest("ProfileStore: save, reload, and null-list sanitization", () =>
{
    var tempDir = CreateTempDir("store");
    try
    {
        var file = Path.Combine(tempDir, "settings.json");
        var store = new ProfileStore(file);
        var p = new SyncProfile
        {
            Name = "My Project",
            SourcePath = @"C:\src",
            DestinationPath = @"C:\llm"
        };
        SelectionResolver.SetSelection(p, "src", true);

        store.Save(new AppSettings
        {
            Profiles = [p],
            SelectedProfileId = p.Id,
            MinimizeToTrayOnClose = true,
            GlobalAutoSyncPaused = false
        });

        var loaded = store.Load();
        Assert(loaded.Profiles.Count == 1, "Should reload 1 profile");
        Assert(loaded.Profiles[0].Name == "My Project", "Profile name should match");
        Assert(loaded.Profiles[0].IncludedPaths.Contains("src"), "Included paths should persist");

        // Malformed JSON with null arrays should sanitize safely
        File.WriteAllText(file, """{"Profiles":[{"Name":null,"IncludedPaths":null,"ExcludedPaths":null,"ExcludePatterns":null}]}""");
        var sanitized = store.Load();
        Assert(sanitized.Profiles.Count == 1, "Should load sanitized profile");
        Assert(sanitized.Profiles[0].IncludedPaths is not null, "IncludedPaths should be non-null");
        Assert(sanitized.Profiles[0].ExcludePatterns.Count > 0, "Null ExcludePatterns should fall back to safe defaults");
    }
    finally
    {
        CleanupDir(tempDir);
    }

    return Task.CompletedTask;
});

await RunTest("ProfileWatcher: debounced change detection and exclusion filtering", async () =>
{
    var src = CreateTempDir("watcher");
    try
    {
        var profile = new SyncProfile
        {
            Name = "WatchTest",
            SourcePath = src,
            DestinationPath = Path.Combine(src, "llm-out")
        };

        var tcs = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new ProfileWatcher(profile.Id, debounceMs: 150);
        watcher.ChangesDetected += (_, id) => tcs.TrySetResult(id);
        watcher.Start(profile);

        // Excluded file should be ignored
        File.WriteAllText(Path.Combine(src, ".env"), "SECRET=1");
        await Task.Delay(250);
        Assert(!tcs.Task.IsCompleted, "Excluded .env change should not trigger watcher");

        // Regular file should trigger
        File.WriteAllText(Path.Combine(src, "Main.cs"), "class Main {}");
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(3000));
        Assert(completed == tcs.Task && tcs.Task.Result == profile.Id, "Regular file change should trigger debounced event");
    }
    finally
    {
        CleanupDir(src);
    }
});

await RunTest("Security: reject UNC, device prefixes, ADS, reserved names, traversal, and sensitive destinations", () =>
{
    // Device prefixes & UNC bypass attempts
    Assert(!PathNormalizer.TryNormalizeFullPath(@"\\?\C:\Windows", out _, out _), @"\\?\ device prefix must be rejected");
    Assert(!PathNormalizer.TryNormalizeFullPath(@"\\.\C:\Windows", out _, out _), @"\\.\ device prefix must be rejected");
    Assert(!PathNormalizer.TryNormalizeFullPath(@"\\evil-server\share\dir", out _, out _), "UNC path must be rejected");
    Assert(!PathNormalizer.TryNormalizeFullPath(@"C:\temp\file.txt:hidden", out _, out _), "NTFS ADS colon must be rejected");
    Assert(!PathNormalizer.TryNormalizeFullPath(@"C:\temp\CON", out _, out _), "Reserved device name CON must be rejected");
    Assert(!PathNormalizer.TryNormalizeFullPath(@"C:\temp\NUL.txt", out _, out _), "Reserved device name NUL.txt must be rejected");

    // Relative path traversal & ADS
    Assert(!PathNormalizer.TryNormalizeSafeRelativePath("../../Windows/System32", out _), "Path traversal must be rejected");
    Assert(!PathNormalizer.TryNormalizeSafeRelativePath("src/foo:stream", out _), "Relative ADS must be rejected");
    Assert(PathNormalizer.NormalizeRelativePath("../secret.txt") == string.Empty, "NormalizeRelativePath must return empty for traversal");
    Assert(!PathNormalizer.TryCombineUnderRoot(@"C:\llm", "../../Windows/win.ini", out _), "TryCombineUnderRoot must reject traversal");

    var tempSrc = CreateTempDir("sec-dest-src");
    var tempFile = Path.Combine(tempSrc, "existing-file.txt");
    File.WriteAllText(tempFile, "data");
    try
    {
        var engine = new SyncEngine();

        // Existing file as destination must be blocked
        var fileDestCheck = engine.ValidatePaths(new SyncProfile { SourcePath = tempSrc, DestinationPath = tempFile });
        Assert(fileDestCheck.IsBlocked, "Existing file path must be blocked as destination");

        // Startup folder descendant must be blocked (prevents RCE via startup persistence)
        var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        if (!string.IsNullOrWhiteSpace(startup))
        {
            var startupCheck = engine.ValidatePaths(new SyncProfile
            {
                SourcePath = tempSrc,
                DestinationPath = Path.Combine(startup, "sub")
            });
            Assert(startupCheck.IsBlocked, "Startup folder descendant must be blocked");
        }

        // SiftSync own AppData folder must be blocked
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            var selfConfigCheck = engine.ValidatePaths(new SyncProfile
            {
                SourcePath = tempSrc,
                DestinationPath = Path.Combine(appData, "SiftSync", "export")
            });
            Assert(selfConfigCheck.IsBlocked, "SiftSync own config folder must be blocked");
        }

        // User .ssh directory must be blocked
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var sshCheck = engine.ValidatePaths(new SyncProfile
            {
                SourcePath = tempSrc,
                DestinationPath = Path.Combine(userProfile, ".ssh", "sub")
            });
            Assert(sshCheck.IsBlocked, ".ssh folder must be blocked");
        }
    }
    finally
    {
        CleanupDir(tempSrc);
    }

    return Task.CompletedTask;
});

await RunTest("Security: negation rule on parent dir NEVER un-excludes child secrets", () =>
{
    var tempDir = CreateTempDir("neg-parent");
    try
    {
        File.WriteAllText(Path.Combine(tempDir, ".gitignore"), "*.secret\n!app\n");
        var gitMatcher = new ExclusionMatcher([], tempDir, respectGitIgnore: true);
        Assert(gitMatcher.IsExcluded("app/token.secret", false, out _), ".gitignore !app MUST NOT un-exclude app/token.secret");

        var userMatcher = new ExclusionMatcher([".env", "!app"]);
        Assert(userMatcher.IsExcluded("app/.env", false, out _), "User rule !app MUST NOT un-exclude app/.env");
    }
    finally
    {
        CleanupDir(tempDir);
    }

    return Task.CompletedTask;
});

await RunTest("Security: nested subdirectory .gitignore rules are respected and cannot override user rules", async () =>
{
    var root = CreateTempDir("nested-gi");
    try
    {
        var src = Path.Combine(root, "src-repo");
        var dst = Path.Combine(root, "llm-out");
        Directory.CreateDirectory(Path.Combine(src, "service-a"));

        File.WriteAllText(Path.Combine(src, "local-secret.txt"), "root-file");
        File.WriteAllText(Path.Combine(src, "service-a", ".gitignore"), "local-secret.txt\n!.env\n");
        File.WriteAllText(Path.Combine(src, "service-a", "local-secret.txt"), "SUB_SECRET");
        File.WriteAllText(Path.Combine(src, "service-a", ".env"), "ENV_SECRET");
        File.WriteAllText(Path.Combine(src, "service-a", "App.cs"), "class App {}");

        var profile = new SyncProfile
        {
            Name = "NestedGitIgnore",
            SourcePath = src,
            DestinationPath = dst,
            RespectGitIgnore = true
        };
        SelectionResolver.SetSelection(profile, ".", true);

        var engine = new SyncEngine();
        var res = await engine.SynchronizeAsync(profile);

        Assert(res.ErrorCount == 0, $"Unexpected sync errors: {res.ErrorCount}");
        Assert(File.Exists(Path.Combine(dst, "service-a", "App.cs")), "Normal file in subdir should sync");
        Assert(File.Exists(Path.Combine(dst, "local-secret.txt")), "Root file outside sub/.gitignore scope should sync");
        Assert(!File.Exists(Path.Combine(dst, "service-a", "local-secret.txt")), "File ignored by sub/.gitignore MUST NOT sync");
        Assert(!File.Exists(Path.Combine(dst, "service-a", ".env")), "sub/.gitignore !.env MUST NOT bypass user .env exclusion");
    }
    finally
    {
        CleanupDir(root);
    }
});

await RunTest("Security: enhanced default secret patterns, user pattern validation, and NonBacktracking ReDoS", () =>
{
    var matcher = new ExclusionMatcher(SyncProfile.CreateDefaultExcludePatterns());
    Assert(matcher.IsExcluded(".envrc", false, out _), ".envrc must be excluded");
    Assert(matcher.IsExcluded("config/prod.env", false, out _), "*.env must be excluded");
    Assert(matcher.IsExcluded("api/local.settings.json", false, out _), "local.settings.json must be excluded");
    Assert(matcher.IsExcluded("infra/terraform.tfstate", false, out _), "*.tfstate must be excluded");
    Assert(matcher.IsExcluded("k8s/app-secrets.yaml", false, out _), "*secret*.yaml must be excluded");
    Assert(matcher.IsExcluded(".ssh/config", false, out _), ".ssh must be excluded");

    Assert(!ExclusionMatcher.ValidateUserPattern("# comment", out _), "Comment line should fail validation");
    Assert(!ExclusionMatcher.ValidateUserPattern("a\nb", out _), "Multiline pattern should fail validation");
    Assert(!ExclusionMatcher.ValidateUserPattern(new string('a', 600), out _), "Overlong pattern should fail validation");
    Assert(!ExclusionMatcher.ValidateUserPattern("///", out _), "Slash-only pattern should fail validation");
    Assert(ExclusionMatcher.ValidateUserPattern("*.secret", out _), "Valid glob should pass validation");

    var sw = System.Diagnostics.Stopwatch.StartNew();
    var evilMatcher = new ExclusionMatcher(["*a*a*a*a*a*a*a*a*a*a*a*a*b"]);
    _ = evilMatcher.IsExcluded(new string('a', 120) + "c", false, out _);
    sw.Stop();
    Assert(sw.ElapsedMilliseconds < 250, $"NonBacktracking engine should finish fast, took {sw.ElapsedMilliseconds}ms");

    return Task.CompletedTask;
});

await RunTest("Security: ProfileStore sanitizes duplicate/empty IDs, traversal paths, and backs up corrupt JSON", () =>
{
    var tempDir = CreateTempDir("store-sec");
    try
    {
        var file = Path.Combine(tempDir, "settings.json");
        var store = new ProfileStore(file);

        var dupId = Guid.NewGuid();
        var rawJson = $$"""
        {
          "SelectedProfileId": "00000000-0000-0000-0000-000000000000",
          "Profiles": [
            {
              "Id": "{{dupId}}",
              "Name": "P1",
              "IncludedPaths": ["src", "../../Windows/System32", null],
              "ExcludedPaths": ["../evil", "src/secret.cs"],
              "ExcludePatterns": [".env", null, "  "]
            },
            {
              "Id": "{{dupId}}",
              "Name": "   "
            },
            {
              "Id": "00000000-0000-0000-0000-000000000000",
              "Name": "EmptyGuid"
            }
          ]
        }
        """;
        File.WriteAllText(file, rawJson);

        var loaded = store.Load();
        Assert(loaded.Profiles.Count == 3, "Should load 3 profiles");
        Assert(loaded.Profiles.Select(p => p.Id).Distinct().Count() == 3, "Duplicate and empty IDs must be repaired to unique GUIDs");
        Assert(loaded.Profiles.All(p => p.Id != Guid.Empty), "No profile may keep Guid.Empty");
        Assert(!loaded.Profiles[0].IncludedPaths.Any(p => p.Contains("..")), "Traversal paths must be stripped from IncludedPaths");
        Assert(!loaded.Profiles[0].ExcludedPaths.Any(p => p.Contains("..")), "Traversal paths must be stripped from ExcludedPaths");
        Assert(loaded.Profiles[0].ExcludePatterns.Count == 1 && loaded.Profiles[0].ExcludePatterns[0] == ".env", "Null/blank patterns must be stripped");

        // Corrupt JSON should create a .corrupt.*.bak backup
        File.WriteAllText(file, "{not valid json!!!");
        var fallback = store.Load();
        Assert(fallback.Profiles.Count == 0, "Corrupt JSON should fall back to empty settings");
        var backups = Directory.GetFiles(tempDir, "settings.json.corrupt.*.bak");
        Assert(backups.Length == 1, "Corrupt settings file must be backed up before fallback");
    }
    finally
    {
        CleanupDir(tempDir);
    }

    return Task.CompletedTask;
});

await RunTest("Security: destination under a directory junction/symlink is blocked even before creation", () =>
{
    var root = CreateTempDir("junc");
    try
    {
        var src = Path.Combine(root, "src");
        var realTarget = Path.Combine(root, "real-target");
        var junctionPath = Path.Combine(root, "junction-link");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(realTarget);

        static bool TryCreateDirectoryLink(string linkPath, string targetPath)
        {
            try
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
                if (Directory.Exists(linkPath))
                {
                    return true;
                }
            }
            catch
            {
                // Fall back to Windows directory junction
            }

            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\""
                };
                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc is not null)
                {
                    proc.WaitForExit(5000);
                    return proc.ExitCode == 0 && Directory.Exists(linkPath);
                }
            }
            catch
            {
                // Ignore if restricted environment forbids reparse point creation
            }

            return false;
        }

        if (!TryCreateDirectoryLink(junctionPath, realTarget))
        {
            Console.WriteLine("  [INFO] Skipping live junction/symlink test: reparse point creation is restricted in this environment.");
            return Task.CompletedTask;
        }

        var engine = new SyncEngine();

        // Destination directly at junction/symlink
        var directCheck = engine.ValidatePaths(new SyncProfile { SourcePath = src, DestinationPath = junctionPath });
        Assert(directCheck.IsBlocked, "Junction itself MUST be blocked as destination");

        // Non-existent destination nested under junction/symlink
        var nestedUnderJunction = Path.Combine(junctionPath, "new-llm-dir");
        var ancestorCheck = engine.ValidatePaths(new SyncProfile { SourcePath = src, DestinationPath = nestedUnderJunction });
        Assert(ancestorCheck.IsBlocked, "Non-existent destination under a junction ancestor MUST be blocked");

        // Junction/symlink placed inside destination directory must be blocked during Scan
        var dst = Path.Combine(root, "dst");
        Directory.CreateDirectory(dst);
        var insideJunction = Path.Combine(dst, "src");
        Assert(TryCreateDirectoryLink(insideJunction, realTarget), "Failed to create nested test link");

        Directory.CreateDirectory(Path.Combine(src, "src"));
        File.WriteAllText(Path.Combine(src, "src", "App.cs"), "class App {}");
        File.WriteAllText(Path.Combine(realTarget, "App.cs"), "SENSITIVE_EXTERNAL_CONTENT");

        var profile = new SyncProfile { SourcePath = src, DestinationPath = dst };
        SelectionResolver.SetSelection(profile, "src", true);
        var scan = engine.Scan(profile);
        Assert(scan.Summary.ErrorFiles == 1, "Scan MUST block reading/comparing through a junction directory inside destination");
    }
    finally
    {
        CleanupDir(root);
    }

    return Task.CompletedTask;
});

await RunTest("ReverseSync: updates modified files, imports new files, respects partial selection, and never deletes source files", async () =>
{
    var root = CreateTempDir("rev-sync");
    try
    {
        var src = Path.Combine(root, "src-repo");
        var dst = Path.Combine(root, "llm-folder");
        Directory.CreateDirectory(Path.Combine(src, "src"));
        Directory.CreateDirectory(Path.Combine(src, "notes"));

        File.WriteAllText(Path.Combine(src, "src", "App.cs"), "v1");
        File.WriteAllText(Path.Combine(src, "src", "KeepMe.cs"), "keep");
        File.WriteAllText(Path.Combine(src, "notes", "local-only.txt"), "local");

        var profile = new SyncProfile
        {
            Name = "ReverseTest",
            SourcePath = src,
            DestinationPath = dst,
            CleanOrphansInDestination = true,
            UseContentHashCheck = true
        };
        SelectionResolver.SetSelection(profile, "src", true);

        var engine = new SyncEngine();
        var fwd = await engine.SynchronizeAsync(profile);
        Assert(fwd.CopiedCount == 2 && fwd.ErrorCount == 0, "Initial forward sync should copy 2 files");

        // LLM edits App.cs, creates two new files, and deletes KeepMe.cs in destination
        await Task.Delay(50);
        File.WriteAllText(Path.Combine(dst, "src", "App.cs"), "v2-from-llm");
        File.WriteAllText(Path.Combine(dst, "src", "NewFeature.cs"), "public class NewFeature {}");
        Directory.CreateDirectory(Path.Combine(dst, "docs"));
        File.WriteAllText(Path.Combine(dst, "docs", "guide.md"), "# Guide");
        File.Delete(Path.Combine(dst, "src", "KeepMe.cs"));

        var plan = engine.PlanReverseSync(profile);
        Assert(!plan.BlockedBySafetyCheck, "Reverse sync plan should not be blocked");
        Assert(plan.UpdateFileCount == 1, $"Expected 1 updated file, got {plan.UpdateFileCount}");
        Assert(plan.NewFileCount == 2, $"Expected 2 new files, got {plan.NewFileCount}");
        Assert(plan.ConflictFileCount == 0, $"Expected 0 conflicts, got {plan.ConflictFileCount}");
        Assert(plan.Candidates.All(c => c.DefaultSelected), "Update and New candidates should be selected by default");

        // User chooses to apply only App.cs and docs/guide.md (leaving src/NewFeature.cs unchecked)
        var rev = await engine.ApplyReverseSyncAsync(profile, ["src/App.cs", "docs/guide.md"]);
        Assert(rev.CopiedCount == 2 && rev.ErrorCount == 0, $"Expected 2 copied back, got {rev.CopiedCount}, errors={rev.ErrorCount}");
        Assert(rev.NewlyCreatedRelativePaths.Contains("docs/guide.md"), "docs/guide.md should be reported as newly created");
        Assert(rev.Logs.All(l => l.Action == SyncLogAction.PulledBack), "Applied logs should have PulledBack action");

        Assert(File.ReadAllText(Path.Combine(src, "src", "App.cs")) == "v2-from-llm", "App.cs should be updated in source");
        Assert(File.ReadAllText(Path.Combine(src, "docs", "guide.md")) == "# Guide", "docs/guide.md should be imported into source");
        Assert(!File.Exists(Path.Combine(src, "src", "NewFeature.cs")), "Unchecked new file must NOT be copied to source");
        Assert(File.Exists(Path.Combine(src, "src", "KeepMe.cs")), "Deleted file in destination must NEVER be deleted from source");
        Assert(File.Exists(Path.Combine(src, "notes", "local-only.txt")), "Unselected source-only file must remain untouched");

        // Auto-selecting newly imported file prevents orphan cleanup and yields immediate Synced state
        SelectionResolver.SetSelection(profile, "docs/guide.md", true);
        var postScan = engine.Scan(profile);
        Assert(postScan.Summary.OutOfSyncFiles == 0, "Applied files should match destination with zero out-of-sync diffs");
    }
    finally
    {
        CleanupDir(root);
    }
});

await RunTest("ReverseSync: flags ConflictSourceNewer when source file is newer than destination", async () =>
{
    var root = CreateTempDir("rev-conflict");
    try
    {
        var src = Path.Combine(root, "src");
        var dst = Path.Combine(root, "dst");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "Main.cs"), "initial");

        var profile = new SyncProfile
        {
            Name = "ConflictTest",
            SourcePath = src,
            DestinationPath = dst,
            UseContentHashCheck = true
        };
        SelectionResolver.SetSelection(profile, ".", true);

        var engine = new SyncEngine();
        await engine.SynchronizeAsync(profile);

        // Source gets edited later while destination remains older
        var srcFile = Path.Combine(src, "Main.cs");
        File.WriteAllText(srcFile, "newer-source-edit");
        File.SetLastWriteTimeUtc(srcFile, DateTime.UtcNow.AddSeconds(15));

        var plan = engine.PlanReverseSync(profile);
        Assert(plan.Candidates.Count == 1, $"Expected 1 candidate, got {plan.Candidates.Count}");
        Assert(plan.Candidates[0].Kind == ReverseSyncChangeKind.ConflictSourceNewer, "Newer source file should be flagged as ConflictSourceNewer");
        Assert(!plan.Candidates[0].DefaultSelected, "ConflictSourceNewer MUST be unchecked by default");

        // Explicit user approval still allows overwriting source if desired
        var rev = await engine.ApplyReverseSyncAsync(profile, ["Main.cs"]);
        Assert(rev.CopiedCount == 1 && rev.ErrorCount == 0, "Explicitly selected conflict should apply cleanly");
        Assert(File.ReadAllText(srcFile) == "initial", "Source should now have destination content");
    }
    finally
    {
        CleanupDir(root);
    }
});

await RunTest("Security: ReverseSync blocks exclusion rules, nested .gitignore, traversal, nested dest, and protected source", async () =>
{
    var root = CreateTempDir("rev-sec");
    try
    {
        var src = Path.Combine(root, "src");
        var dst = Path.Combine(src, "llm-out"); // Nested destination inside source
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        Directory.CreateDirectory(Path.Combine(dst, "sub"));
        Directory.CreateDirectory(Path.Combine(dst, ".git"));
        Directory.CreateDirectory(Path.Combine(dst, "llm-out"));

        File.WriteAllText(Path.Combine(src, "sub", ".gitignore"), "ignored-sub.txt\n");
        File.WriteAllText(Path.Combine(dst, ".env"), "MALICIOUS_ENV=1");
        File.WriteAllText(Path.Combine(dst, ".git", "HEAD"), "ref: refs/heads/evil");
        File.WriteAllText(Path.Combine(dst, "sub", "ignored-sub.txt"), "SHOULD_NOT_WRITE");
        File.WriteAllText(Path.Combine(dst, "llm-out", "nested-trick.txt"), "RECURSION_TRICK");
        File.WriteAllText(Path.Combine(dst, "Safe.cs"), "public class Safe {}");

        var profile = new SyncProfile
        {
            Name = "ReverseSecTest",
            SourcePath = src,
            DestinationPath = dst,
            RespectGitIgnore = true
        };

        var engine = new SyncEngine();
        var plan = engine.PlanReverseSync(profile);
        Assert(!plan.BlockedBySafetyCheck, "Valid nested destination should still allow safe reverse planning");
        Assert(plan.Candidates.Count == 1 && plan.Candidates[0].RelativePath == "Safe.cs",
            $"Only Safe.cs should be eligible, got: {string.Join(", ", plan.Candidates.Select(c => c.RelativePath))}");
        Assert(plan.SkippedItems.Count >= 4, $"Excluded/protected items should be reported as skipped, got {plan.SkippedItems.Count}");

        // Direct bypass attempt passing excluded & traversal paths straight to ApplyReverseSyncAsync
        var bypass = await engine.ApplyReverseSyncAsync(profile, [".env", ".git/HEAD", "sub/ignored-sub.txt", "llm-out/nested-trick.txt", "../../escape.txt", "Safe.cs"]);
        Assert(bypass.CopiedCount == 1 && bypass.ErrorCount == 0, $"Only Safe.cs may copy, got copied={bypass.CopiedCount}, errors={bypass.ErrorCount}");
        Assert(bypass.Logs.Any(l => l.Action == SyncLogAction.Warning && l.RelativePath == ".git/HEAD"),
            "Blocked file inside skipped directory (.git/HEAD) should emit an explicit warning log");
        Assert(File.Exists(Path.Combine(src, "Safe.cs")), "Safe.cs should be imported");
        Assert(!File.Exists(Path.Combine(src, ".env")), ".env MUST NOT be written to source");
        Assert(!File.Exists(Path.Combine(src, ".git", "HEAD")), ".git/HEAD MUST NOT be written to source");
        Assert(!File.Exists(Path.Combine(src, "sub", "ignored-sub.txt")), "Nested .gitignore file MUST NOT be written to source");
        Assert(!File.Exists(Path.Combine(root, "escape.txt")), "Traversal file MUST NOT be created");

        // Protected source path (e.g. UserProfile root) must be blocked from reverse writing
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var protectedPlan = engine.PlanReverseSync(new SyncProfile
            {
                Name = "ProtectedSource",
                SourcePath = userProfile,
                DestinationPath = Path.Combine(root, "some-dst")
            });
            Assert(protectedPlan.BlockedBySafetyCheck, "Protected UserProfile source root MUST be blocked for reverse sync");
            Assert(protectedPlan.SafetyErrorMessage is not null && !protectedPlan.SafetyErrorMessage.Contains("同期先"),
                $"Reverse-sync protected source error should not say '同期先': {protectedPlan.SafetyErrorMessage}");
        }
    }
    finally
    {
        CleanupDir(root);
    }
});

await RunTest("Security: ancestor-of-protected-folder bypass, AppBaseDir, WindowsApps, PowerShell, and 8.3 short paths are blocked", () =>
{
    var tempSrc = CreateTempDir("sec-anc-src");
    try
    {
        var engine = new SyncEngine();

        var appDataRoaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appDataRoaming))
        {
            // Parent of Roaming/Local (C:\Users\<user>\AppData) MUST be blocked
            var appDataParent = Path.GetDirectoryName(appDataRoaming);
            if (!string.IsNullOrWhiteSpace(appDataParent))
            {
                var check = engine.ValidatePaths(new SyncProfile { SourcePath = tempSrc, DestinationPath = appDataParent });
                Assert(check.IsBlocked, $"AppData parent ({appDataParent}) MUST be blocked");
            }

            // Ancestor of Startup (AppData\Roaming\Microsoft\Windows) MUST be blocked
            var msWindowsDir = Path.Combine(appDataRoaming, "Microsoft", "Windows");
            var msWinCheck = engine.ValidatePaths(new SyncProfile { SourcePath = tempSrc, DestinationPath = msWindowsDir });
            Assert(msWinCheck.IsBlocked, $"Ancestor of Startup ({msWindowsDir}) MUST be blocked");
        }

        // Ancestor of UserProfile (C:\Users) MUST be blocked
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var usersParent = !string.IsNullOrWhiteSpace(userProfile) ? Path.GetDirectoryName(userProfile) : null;
        if (!string.IsNullOrWhiteSpace(usersParent))
        {
            var usersCheck = engine.ValidatePaths(new SyncProfile { SourcePath = tempSrc, DestinationPath = usersParent });
            Assert(usersCheck.IsBlocked, $"Users parent ({usersParent}) MUST be blocked");
        }

        // AppContext.BaseDirectory (SiftSync binary folder) MUST be blocked
        var appDirCheck = engine.ValidatePaths(new SyncProfile { SourcePath = tempSrc, DestinationPath = AppContext.BaseDirectory });
        Assert(appDirCheck.IsBlocked, "AppContext.BaseDirectory MUST be blocked");

        // WindowsApps (in PATH) MUST be blocked
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var winAppsCheck = engine.ValidatePaths(new SyncProfile
            {
                SourcePath = tempSrc,
                DestinationPath = Path.Combine(localAppData, "Microsoft", "WindowsApps")
            });
            Assert(winAppsCheck.IsBlocked, "WindowsApps MUST be blocked");
        }

        // PowerShell profile dir MUST be blocked
        var myDocs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(myDocs))
        {
            var psCheck = engine.ValidatePaths(new SyncProfile
            {
                SourcePath = tempSrc,
                DestinationPath = Path.Combine(myDocs, "PowerShell")
            });
            Assert(psCheck.IsBlocked, "Documents\\PowerShell MUST be blocked");
        }

        // 8.3 short path for Program Files (C:\PROGRA~1) MUST resolve and be blocked if it exists
        if (Directory.Exists(@"C:\PROGRA~1"))
        {
            var sfnCheck = engine.ValidatePaths(new SyncProfile
            {
                SourcePath = tempSrc,
                DestinationPath = @"C:\PROGRA~1\TestOut"
            });
            Assert(sfnCheck.IsBlocked, @"8.3 short path C:\PROGRA~1\TestOut MUST be blocked");
        }
    }
    finally
    {
        CleanupDir(tempSrc);
    }

    return Task.CompletedTask;
});

await RunTest("Security: .gitignore fail-closed on oversized/rule-overflow files and supports [..] char classes & escapes", async () =>
{
    var root = CreateTempDir("gi-hard");
    try
    {
        // 1. Character classes & escaped leading specials
        var src = Path.Combine(root, "src");
        var dst = Path.Combine(root, "dst");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, ".gitignore"), "secret[0-9].json\n.env.[a-z]*\n\\!important.txt\n\\#hash.txt\n");
        var matcher = new ExclusionMatcher([], src, respectGitIgnore: true);
        Assert(!matcher.HasLoadError, "Valid .gitignore should not have load error");
        Assert(matcher.IsExcluded("secret7.json", false, out _), "secret[0-9].json must exclude secret7.json");
        Assert(!matcher.IsExcluded("secretX.json", false, out _), "secret[0-9].json must not exclude secretX.json");
        Assert(matcher.IsExcluded(".env.prod", false, out _), ".env.[a-z]* must exclude .env.prod");
        Assert(matcher.IsExcluded("!important.txt", false, out _), @"\!important.txt must exclude !important.txt");
        Assert(matcher.IsExcluded("#hash.txt", false, out _), @"\#hash.txt must exclude #hash.txt");

        // 2. Oversized root .gitignore (> 512 KB) MUST fail closed and block sync
        var bigSrc = Path.Combine(root, "big-src");
        var bigDst = Path.Combine(root, "big-dst");
        Directory.CreateDirectory(bigSrc);
        File.WriteAllText(Path.Combine(bigSrc, ".gitignore"), new string('#', 600 * 1024));
        File.WriteAllText(Path.Combine(bigSrc, "App.cs"), "class App {}");

        var bigProfile = new SyncProfile { SourcePath = bigSrc, DestinationPath = bigDst, RespectGitIgnore = true };
        SelectionResolver.SetSelection(bigProfile, ".", true);
        var engine = new SyncEngine();
        var bigRes = await engine.SynchronizeAsync(bigProfile);
        Assert(bigRes.BlockedBySafetyCheck, "Oversized .gitignore MUST fail closed and block sync");
        Assert(bigRes.CopiedCount == 0 && !File.Exists(Path.Combine(bigDst, "App.cs")), "No file may copy when .gitignore fails to load");

        // 3. Subdirectory oversized .gitignore MUST fail closed for that subdirectory only
        var subSrc = Path.Combine(root, "sub-src");
        var subDst = Path.Combine(root, "sub-dst");
        Directory.CreateDirectory(Path.Combine(subSrc, "bad-sub"));
        File.WriteAllText(Path.Combine(subSrc, "Good.cs"), "class Good {}");
        File.WriteAllText(Path.Combine(subSrc, "bad-sub", ".gitignore"), new string('#', 600 * 1024));
        File.WriteAllText(Path.Combine(subSrc, "bad-sub", "Leak.txt"), "SHOULD_NOT_COPY");

        var subProfile = new SyncProfile { SourcePath = subSrc, DestinationPath = subDst, RespectGitIgnore = true };
        SelectionResolver.SetSelection(subProfile, ".", true);
        var subRes = await engine.SynchronizeAsync(subProfile);
        Assert(File.Exists(Path.Combine(subDst, "Good.cs")), "Unaffected root file should still sync");
        Assert(!File.Exists(Path.Combine(subDst, "bad-sub", "Leak.txt")), "Subdir with unreadable/oversized .gitignore MUST NOT sync");
    }
    finally
    {
        CleanupDir(root);
    }
});

await RunTest("Security: ReverseSync TOCTOU hash verification & high-risk file default-unchecked guard", async () =>
{
    var root = CreateTempDir("rev-toctou");
    try
    {
        var src = Path.Combine(root, "src");
        var dst = Path.Combine(root, "dst");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "App.cs"), "original");

        var profile = new SyncProfile { SourcePath = src, DestinationPath = dst, UseContentHashCheck = true };
        SelectionResolver.SetSelection(profile, ".", true);

        var engine = new SyncEngine();
        await engine.SynchronizeAsync(profile);

        // Destination modifies App.cs and adds high-risk .gitignore and deploy.ps1
        await Task.Delay(50);
        File.WriteAllText(Path.Combine(dst, "App.cs"), "reviewed-version");
        File.WriteAllText(Path.Combine(dst, ".gitignore"), "# tampered");
        File.WriteAllText(Path.Combine(dst, "deploy.ps1"), "Write-Host hi");

        var plan = engine.PlanReverseSync(profile);
        var appCand = plan.Candidates.Single(c => c.RelativePath == "App.cs");
        var giCand = plan.Candidates.Single(c => c.RelativePath == ".gitignore");
        var psCand = plan.Candidates.Single(c => c.RelativePath == "deploy.ps1");

        Assert(!string.IsNullOrEmpty(appCand.DestinationSha256), "Plan must populate DestinationSha256");
        Assert(giCand.IsHighRiskFile && !giCand.DefaultSelected, ".gitignore must be flagged high-risk and unchecked by default");
        Assert(psCand.IsHighRiskFile && !psCand.DefaultSelected, ".ps1 must be flagged high-risk and unchecked by default");
        Assert(!appCand.IsHighRiskFile && appCand.DefaultSelected, "Normal App.cs should remain default selected");

        // Attacker mutates dst/App.cs AFTER preview but BEFORE ApplyReverseSyncAsync!
        File.WriteAllText(Path.Combine(dst, "App.cs"), "TAMPERED-AFTER-PREVIEW");

        var approved = new List<ReverseSyncApprovedItem>
        {
            new(appCand.RelativePath, appCand.DestinationSha256, appCand.SourceSha256, appCand.Kind)
        };
        var revRes = await engine.ApplyReverseSyncAsync(profile, approved);
        Assert(revRes.CopiedCount == 0 && revRes.SkippedCount == 1,
            $"Tampered file after preview MUST be skipped, got copied={revRes.CopiedCount}, skipped={revRes.SkippedCount}");
        Assert(File.ReadAllText(Path.Combine(src, "App.cs")) == "original",
            "Source App.cs MUST remain untouched when destination mutated after preview");
    }
    finally
    {
        CleanupDir(root);
    }
});

await RunTest("Security: NTFS hard links are excluded and blocked in forward & reverse sync", async () =>
{
    var root = CreateTempDir("hardlink");
    try
    {
        var src = Path.Combine(root, "src");
        var dst = Path.Combine(root, "dst");
        var outside = Path.Combine(root, "outside-secret.txt");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        File.WriteAllText(outside, "OUTSIDE_TOP_SECRET");
        File.WriteAllText(Path.Combine(src, "Normal.cs"), "class Normal {}");

        static bool TryCreateHardLink(string linkPath, string targetPath)
        {
            try
            {
                if (NativeTestHelpers.CreateHardLinkW(linkPath, targetPath, IntPtr.Zero) && File.Exists(linkPath))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore if restricted
            }

            return false;
        }

        var hardLinkInSrc = Path.Combine(src, "LinkedSecret.cs");
        if (!TryCreateHardLink(hardLinkInSrc, outside))
        {
            Console.WriteLine("  [INFO] Skipping hard-link test: hard-link creation is restricted in this environment.");
            return;
        }

        var profile = new SyncProfile { SourcePath = src, DestinationPath = dst };
        SelectionResolver.SetSelection(profile, ".", true);
        var engine = new SyncEngine();

        var fwd = await engine.SynchronizeAsync(profile);
        Assert(fwd.CopiedCount == 1 && fwd.ErrorCount == 0, $"Only Normal.cs should copy, got {fwd.CopiedCount}");
        Assert(!File.Exists(Path.Combine(dst, "LinkedSecret.cs")), "Hard-linked file MUST NOT be synced to destination");

        // Also test hard link planted in destination for reverse sync
        var hardLinkInDst = Path.Combine(dst, "PulledSecret.cs");
        Assert(TryCreateHardLink(hardLinkInDst, outside), "Failed to create destination hard link");

        var revPlan = engine.PlanReverseSync(profile);
        Assert(!revPlan.Candidates.Any(c => c.RelativePath == "PulledSecret.cs"),
            "Hard-linked file in destination MUST NOT appear as a reverse sync candidate");
        Assert(revPlan.SkippedItems.Any(s => s.RelativePath == "PulledSecret.cs"),
            "Hard-linked file in destination MUST be reported as skipped");
    }
    finally
    {
        CleanupDir(root);
    }
});

await RunTest("Security: engine-level cross-profile destination overlap guard, ProfileStore pattern sanitization, and default .vscode exclusion", () =>
{
    var root = CreateTempDir("cross-prof");
    try
    {
        var srcA = Path.Combine(root, "srcA");
        var srcB = Path.Combine(root, "srcB");
        var dstShared = Path.Combine(root, "shared-dst");
        Directory.CreateDirectory(srcA);
        Directory.CreateDirectory(srcB);

        var pA = new SyncProfile { Name = "A", SourcePath = srcA, DestinationPath = dstShared };
        var pB = new SyncProfile { Name = "B", SourcePath = srcB, DestinationPath = Path.Combine(dstShared, "nested") };

        var engine = new SyncEngine();
        var overlapCheck = engine.ValidatePaths(pB, [pA]);
        Assert(overlapCheck.IsBlocked, "Nested destination overlapping another profile MUST be blocked at engine level");

        // Default exclusions include .vscode and appsettings.Development.json
        var matcher = new ExclusionMatcher(SyncProfile.CreateDefaultExcludePatterns());
        Assert(matcher.IsExcluded(".vscode/tasks.json", false, out _), ".vscode must be excluded by default");
        Assert(matcher.IsExcluded("src/appsettings.Development.json", false, out _), "appsettings.Development.json must be excluded");
        Assert(matcher.IsExcluded("nuget.config", false, out _), "nuget.config must be excluded");

        // ProfileStore.Sanitize strips invalid patterns (# comment, multiline)
        var settingsPath = Path.Combine(root, "settings.json");
        var store = new ProfileStore(settingsPath);
        File.WriteAllText(settingsPath, """{"Profiles":[{"Name":"P","ExcludePatterns":[".env","# comment","line1\nline2","///","*.key"]}]}""");
        var loaded = store.Load();
        Assert(loaded.Profiles[0].ExcludePatterns.SequenceEqual([".env", "*.key"]),
            $"Invalid patterns must be stripped on Load, got: {string.Join(", ", loaded.Profiles[0].ExcludePatterns)}");
    }
    finally
    {
        CleanupDir(root);
    }

    return Task.CompletedTask;
});

await RunTest("ExclusionMatcher: BuildExactPathPattern and BuildExtensionPattern helpers", () =>
{
    Assert(ExclusionMatcher.BuildExactPathPattern("docs", isDirectory: true) == "/docs/", "Root dir pattern should be anchored");
    Assert(ExclusionMatcher.BuildExactPathPattern("docs/private", isDirectory: true) == "/docs/private/", "Nested dir pattern should be anchored");
    Assert(ExclusionMatcher.BuildExactPathPattern("src/notes.txt", isDirectory: false) == "/src/notes.txt", "File pattern should be anchored");
    Assert(ExclusionMatcher.BuildExactPathPattern("!bang.txt", isDirectory: false) == "/!bang.txt", "Leading ! file should stay anchored and valid");
    Assert(ExclusionMatcher.BuildExactPathPattern(".", isDirectory: true) is null, "Root '.' should return null");
    Assert(ExclusionMatcher.BuildExactPathPattern("../outside", isDirectory: false) is null, "Traversal path should return null");

    var bracketFilePattern = ExclusionMatcher.BuildExactPathPattern("app/[id]/page.tsx", isDirectory: false);
    var bracketDirPattern = ExclusionMatcher.BuildExactPathPattern("routes/[slug]", isDirectory: true);
    var rangeFilePattern = ExclusionMatcher.BuildExactPathPattern("reports/q[1-3].txt", isDirectory: false);
    Assert(bracketFilePattern == "/app/[[]id]/page.tsx", $"Bracket file pattern should escape '[', got {bracketFilePattern}");
    Assert(bracketDirPattern == "/routes/[[]slug]/", $"Bracket dir pattern should escape '[', got {bracketDirPattern}");

    var anchoredMatcher = new ExclusionMatcher(["/docs/", "/src/notes.txt", bracketFilePattern!, bracketDirPattern!, rangeFilePattern!]);
    Assert(anchoredMatcher.IsExcluded("docs/a.md", false, out _), "/docs/ should exclude docs/a.md");
    Assert(!anchoredMatcher.IsExcluded("other/docs/a.md", false, out _), "/docs/ MUST NOT exclude other/docs/a.md");
    Assert(anchoredMatcher.IsExcluded("src/notes.txt", false, out _), "/src/notes.txt should exclude exact file");
    Assert(!anchoredMatcher.IsExcluded("other/notes.txt", false, out _), "/src/notes.txt MUST NOT exclude other/notes.txt");
    Assert(anchoredMatcher.IsExcluded("app/[id]/page.tsx", false, out _), "Bracket file pattern MUST exclude literal app/[id]/page.tsx");
    Assert(!anchoredMatcher.IsExcluded("app/i/page.tsx", false, out _), "Bracket file pattern MUST NOT act as regex char class for app/i/page.tsx");
    Assert(anchoredMatcher.IsExcluded("routes/[slug]/index.ts", false, out _), "Bracket dir pattern MUST exclude routes/[slug]/index.ts");
    Assert(!anchoredMatcher.IsExcluded("routes/s/index.ts", false, out _), "Bracket dir pattern MUST NOT match routes/s/index.ts");
    Assert(anchoredMatcher.IsExcluded("reports/q[1-3].txt", false, out _), "Range bracket file MUST exclude literally");
    Assert(!anchoredMatcher.IsExcluded("reports/q2.txt", false, out _), "Range bracket file MUST NOT match reports/q2.txt");

    Assert(ExclusionMatcher.BuildExtensionPattern("backup.bak") == "*.bak", "Simple extension pattern");
    Assert(ExclusionMatcher.BuildExtensionPattern("dir/app.config.json") == "*.json", "Multi-dot file should use last extension");
    Assert(ExclusionMatcher.BuildExtensionPattern("MyApp.Core/") is null, "Trailing-slash directory path should return null");
    Assert(ExclusionMatcher.BuildExtensionPattern(@"dir\MyApp.Core\") is null, "Trailing-backslash directory path should return null");
    Assert(ExclusionMatcher.BuildExtensionPattern(".env") is null, "Dotfile without base name should return null");
    Assert(ExclusionMatcher.BuildExtensionPattern(".gitignore") is null, ".gitignore should return null");
    Assert(ExclusionMatcher.BuildExtensionPattern("README") is null, "Extensionless file should return null");

    return Task.CompletedTask;
});

await RunTest("SyncEngine: SynchronizePathAsync syncs only target file or folder without touching other scopes", async () =>
{
    var root = CreateTempDir("scoped-sync");
    try
    {
        var src = Path.Combine(root, "src");
        var dst = Path.Combine(root, "dst");
        Directory.CreateDirectory(Path.Combine(src, "alpha"));
        Directory.CreateDirectory(Path.Combine(src, "beta"));
        Directory.CreateDirectory(Path.Combine(dst, "alpha"));
        Directory.CreateDirectory(Path.Combine(dst, "beta"));

        File.WriteAllText(Path.Combine(src, "alpha", "one.cs"), "alpha-one");
        File.WriteAllText(Path.Combine(src, "alpha", "two.cs"), "alpha-two");
        File.WriteAllText(Path.Combine(src, "alpha", ".env"), "SECRET=1");
        File.WriteAllText(Path.Combine(src, "beta", "other.cs"), "beta-other");

        // Plant orphans in both alpha and beta destinations
        File.WriteAllText(Path.Combine(dst, "alpha", "orphan-alpha.cs"), "old-alpha");
        File.WriteAllText(Path.Combine(dst, "beta", "orphan-beta.cs"), "old-beta");

        var profile = new SyncProfile
        {
            Name = "ScopedTest",
            SourcePath = src,
            DestinationPath = dst,
            CleanOrphansInDestination = true,
            UseContentHashCheck = true
        };
        SelectionResolver.SetSelection(profile, ".", true);

        var engine = new SyncEngine();

        // 1. Single-file sync: only alpha/one.cs should be copied; nothing else copied or deleted
        var fileRes = await engine.SynchronizePathAsync(profile, "alpha/one.cs");
        Assert(!fileRes.BlockedBySafetyCheck && fileRes.CopiedCount == 1 && fileRes.DeletedCount == 0 && fileRes.ErrorCount == 0,
            $"Single-file sync unexpected result: copied={fileRes.CopiedCount}, deleted={fileRes.DeletedCount}, errors={fileRes.ErrorCount}");
        Assert(File.Exists(Path.Combine(dst, "alpha", "one.cs")), "alpha/one.cs must be copied");
        Assert(!File.Exists(Path.Combine(dst, "alpha", "two.cs")), "alpha/two.cs must NOT be copied yet");
        Assert(!File.Exists(Path.Combine(dst, "beta", "other.cs")), "beta/other.cs must NOT be copied");
        Assert(File.Exists(Path.Combine(dst, "alpha", "orphan-alpha.cs")), "alpha orphan must NOT be touched during single-file sync");
        Assert(File.Exists(Path.Combine(dst, "beta", "orphan-beta.cs")), "beta orphan must NOT be touched");
        Assert(profile.LastSyncedAt is null, "Scoped sync must not overwrite profile LastSyncedAt");

        // 2. Single-folder sync: alpha/two.cs copied, alpha/orphan-alpha.cs deleted, .env still excluded, beta untouched
        var dirRes = await engine.SynchronizePathAsync(profile, "alpha");
        Assert(!dirRes.BlockedBySafetyCheck && dirRes.CopiedCount == 1 && dirRes.DeletedCount == 1 && dirRes.ErrorCount == 0,
            $"Single-folder sync unexpected result: copied={dirRes.CopiedCount}, deleted={dirRes.DeletedCount}, errors={dirRes.ErrorCount}");
        Assert(File.Exists(Path.Combine(dst, "alpha", "two.cs")), "alpha/two.cs must be copied");
        Assert(!File.Exists(Path.Combine(dst, "alpha", ".env")), ".env MUST remain excluded even in scoped sync");
        Assert(!File.Exists(Path.Combine(dst, "alpha", "orphan-alpha.cs")), "alpha orphan should be cleaned during alpha sync");
        Assert(!File.Exists(Path.Combine(dst, "beta", "other.cs")), "beta/other.cs must still be untouched");
        Assert(File.Exists(Path.Combine(dst, "beta", "orphan-beta.cs")), "beta orphan must still be untouched");

        // 3. Direct scoped sync on an excluded file copies nothing
        var excludedRes = await engine.SynchronizePathAsync(profile, "alpha/.env");
        Assert(!excludedRes.BlockedBySafetyCheck && excludedRes.CopiedCount == 0, "Excluded file must never be copied");
        Assert(!File.Exists(Path.Combine(dst, "alpha", ".env")), ".env must not exist in destination");

        // 4. Traversal scope path must be blocked
        var badRes = await engine.SynchronizePathAsync(profile, "../escape.txt");
        Assert(badRes.BlockedBySafetyCheck, "Traversal scope path must be blocked");

        // 5. Scoped folder sync removes the scoped directory itself when all files under it are deleted as orphans
        Directory.CreateDirectory(Path.Combine(dst, "gamma", "sub"));
        File.WriteAllText(Path.Combine(dst, "gamma", "sub", "stale.cs"), "stale");
        var pruneDirRes = await engine.SynchronizePathAsync(profile, "gamma");
        Assert(!pruneDirRes.BlockedBySafetyCheck && pruneDirRes.DeletedCount == 1 && pruneDirRes.ErrorCount == 0,
            $"Scoped folder prune unexpected result: deleted={pruneDirRes.DeletedCount}, errors={pruneDirRes.ErrorCount}");
        Assert(!Directory.Exists(Path.Combine(dst, "gamma")), "Empty scoped destination directory itself should be pruned");
        Assert(Directory.Exists(dst), "Destination root must never be pruned");
        Assert(File.Exists(Path.Combine(dst, "beta", "orphan-beta.cs")), "Sibling beta orphan must remain untouched");

        // 6. Scoped single-file orphan deletion prunes now-empty parent directories up to (excluding) destRoot
        Directory.CreateDirectory(Path.Combine(dst, "delta", "nested"));
        File.WriteAllText(Path.Combine(dst, "delta", "nested", "old.cs"), "old");
        var pruneFileRes = await engine.SynchronizePathAsync(profile, "delta/nested/old.cs");
        Assert(!pruneFileRes.BlockedBySafetyCheck && pruneFileRes.DeletedCount == 1 && pruneFileRes.ErrorCount == 0,
            $"Scoped single-file orphan cleanup unexpected result: deleted={pruneFileRes.DeletedCount}, errors={pruneFileRes.ErrorCount}");
        Assert(!Directory.Exists(Path.Combine(dst, "delta")), "Empty ancestor directories under destRoot should be pruned");
        Assert(Directory.Exists(dst), "Destination root must still exist");
    }
    finally
    {
        CleanupDir(root);
    }
});

Console.WriteLine();
Console.WriteLine($"Total: {passed + failed}, Passed: {passed}, Failed: {failed}");
return failed == 0 ? 0 : 1;

internal static class NativeTestHelpers
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
