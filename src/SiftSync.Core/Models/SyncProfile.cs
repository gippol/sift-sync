namespace SiftSync.Core.Models;

public sealed class SyncProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "新しいプロファイル";
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;

    /// <summary>
    /// Normalized relative paths (forward slashes) explicitly selected for sync.
    /// "." represents the entire source root.
    /// </summary>
    public List<string> IncludedPaths { get; set; } = new();

    /// <summary>
    /// Normalized relative paths explicitly unchecked beneath an included directory.
    /// </summary>
    public List<string> ExcludedPaths { get; set; } = new();

    /// <summary>
    /// Glob/name exclusion patterns (e.g. ".env", ".env.*", "node_modules", "*.key").
    /// </summary>
    public List<string> ExcludePatterns { get; set; } = CreateDefaultExcludePatterns();

    public bool RespectGitIgnore { get; set; } = true;
    public bool AutoSyncEnabled { get; set; } = true;
    public bool CleanOrphansInDestination { get; set; } = true;
    public bool UseContentHashCheck { get; set; } = true;
    public DateTimeOffset? LastSyncedAt { get; set; }

    public static List<string> CreateDefaultExcludePatterns() =>
    [
        // Version control & IDE
        ".git",
        ".svn",
        ".hg",
        ".vs",
        ".vscode",
        ".idea",
        "*.user",
        "*.suo",

        // Secrets, keys & credentials
        ".env",
        ".env.*",
        "*.env",
        ".envrc",
        "*.pem",
        "*.key",
        "*.pfx",
        "*.p12",
        "*.p8",
        "*.ppk",
        "*.jks",
        "*.keystore",
        "*.kdb",
        "*.kdbx",
        "*.ovpn",
        "*.gpg",
        "*.age",
        "*.sops.*",
        "id_rsa*",
        "id_ed25519*",
        "id_ecdsa*",
        "id_dsa*",
        "id_xmss*",
        "*credentials*",
        "credentials*.json",
        "*.secrets",
        "*secret*.json",
        "*secret*.yaml",
        "*secret*.yml",
        "*secret*.toml",
        "*secret*.ini",
        "*token*.json",
        "service-account*.json",
        "local.settings.json",
        "appsettings.Development.json",
        "appsettings.Local.json",
        "appsettings.*.local.json",
        "nuget.config",
        "kubeconfig*",
        "*.kubeconfig",
        "*.tfstate",
        "*.tfstate.*",
        "*.tfvars",
        ".aws",
        ".ssh",
        ".gnupg",
        ".docker",
        ".kube",
        ".npmrc",
        ".yarnrc.yml",
        ".pypirc",
        ".netrc",
        ".htpasswd",
        "*.sqlite",
        "*.sqlite3",
        "*.db",

        // Dependencies & build outputs
        "node_modules",
        "bin",
        "obj",
        "dist",
        "build",
        "out",
        ".next",
        ".nuxt",
        "target",
        "__pycache__",
        ".venv",
        "venv",

        // OS & logs
        "*.log",
        "Thumbs.db",
        ".DS_Store"
    ];

    public SyncProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        SourcePath = SourcePath,
        DestinationPath = DestinationPath,
        IncludedPaths = [.. IncludedPaths],
        ExcludedPaths = [.. ExcludedPaths],
        ExcludePatterns = [.. ExcludePatterns],
        RespectGitIgnore = RespectGitIgnore,
        AutoSyncEnabled = AutoSyncEnabled,
        CleanOrphansInDestination = CleanOrphansInDestination,
        UseContentHashCheck = UseContentHashCheck,
        LastSyncedAt = LastSyncedAt
    };
}
