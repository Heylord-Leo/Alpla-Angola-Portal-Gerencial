namespace AlplaPortal.Application.Interfaces.Storage;

/// <summary>
/// Logical persistent document storage areas managed by the Portal.
/// Each area is resolved deterministically and isolated from the others.
/// Read-only application assets (e.g. TemplatesPath, BrandingPath) are NOT part of this enum
/// and continue to use PathResolutionHelper.
/// </summary>
public enum PersistentStorageArea
{
    Attachments,
    Suppliers,
    ITEquipment,
    Contracts,
    OperationsCardDesign
}

/// <summary>
/// Deterministic, fail-closed resolver for persistent physical document storage.
/// Guarantees:
/// - No directory selection based on existence of alternative/legacy folders.
/// - No dependency on Current Working Directory.
/// - Fully-qualified absolute paths and mandatory environment markers (.storage-environment.json)
///   on every independent root in all non-Development environments (Production, Test, Staging).
/// - Runtime fail-closed verification if a root disappears or is replaced by a junction/symlink after startup.
/// - Strict path traversal, symlink/junction, drive-relative, UNC and cross-area isolation guards.
/// - Backward-compatible normalization of existing SQL storage references.
/// </summary>
public interface IPersistentStoragePathResolver
{
    /// <summary>
    /// Returns the canonical, absolute root directory for the specified storage area.
    /// Throws <see cref="PersistentStorageConfigurationException"/> if the area configuration is invalid.
    /// </summary>
    string GetRootPath(PersistentStorageArea area);

    /// <summary>
    /// Resolves a stored SQL reference (or relative sub-path) within the specified area into a validated,
    /// canonical absolute file path. Normalizes legacy SQL prefixes (e.g. "suppliers/", "data/attachments/contracts/")
    /// without altering the database, and enforces runtime root existence, environment marker,
    /// path traversal, cross-area and symlink/junction protections.
    /// </summary>
    string ResolveFilePath(PersistentStorageArea area, string storedReference);

    /// <summary>
    /// Resolves a subdirectory (e.g. supplierId or contractId) within the specified area,
    /// enforcing runtime root existence, containment and symlink/junction guards.
    /// </summary>
    string ResolveSubdirectoryPath(PersistentStorageArea area, params string[] segments);

    /// <summary>
    /// Validates configuration, environment isolation markers on all independent roots,
    /// root existence and read/write permissions for all persistent storage areas.
    /// </summary>
    PersistentStorageHealthReport ValidateAllAreas(bool ensureDirectoriesAndProbeWrite = true);

    /// <summary>
    /// Validates a single area at runtime (e.g. before reconciliation or destructive cleanup).
    /// Returns true only when the area configuration is valid, its independent root exists,
    /// environment identity marker matches (when non-Development or present), and no symlink violation exists.
    /// </summary>
    bool IsAreaHealthy(PersistentStorageArea area, out string? error);

    /// <summary>
    /// Returns structured diagnostic metadata for all configured areas (safe for logging).
    /// </summary>
    IReadOnlyDictionary<PersistentStorageArea, PersistentStorageAreaDiagnostics> GetDiagnostics();
}

public sealed class PersistentStorageAreaDiagnostics
{
    public PersistentStorageArea Area { get; init; }
    public string ConfigKey { get; init; } = string.Empty;
    public string? RawConfiguredValue { get; init; }
    public string ResolvedPath { get; init; } = string.Empty;
    public string ResolutionSource { get; init; } = string.Empty;
    public bool IsIndependentRoot { get; init; }
    public bool MarkerFilePresent { get; init; }
    public string? MarkerEnvironment { get; init; }
    public bool Exists { get; init; }
    public bool IsWritable { get; init; }
    public string? Error { get; init; }
}

public sealed class PersistentStorageHealthReport
{
    public string EnvironmentName { get; init; } = string.Empty;
    public string NormalizedEnvironmentCode { get; init; } = string.Empty;
    public bool IsDevelopment { get; init; }
    public bool MarkerFilePresent { get; set; }
    public string? MarkerEnvironment { get; set; }
    public bool IsValid => Errors.Count == 0;
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public Dictionary<PersistentStorageArea, PersistentStorageAreaDiagnostics> Areas { get; } = new();
}

/// <summary>
/// Thrown when persistent storage configuration, root directory, environment identity
/// or permissions are invalid. Always fail-closed (never silently falls back).
/// </summary>
public sealed class PersistentStorageConfigurationException : InvalidOperationException
{
    public PersistentStorageArea? Area { get; }
    public string? ConfigKey { get; }

    public PersistentStorageConfigurationException(
        string message,
        PersistentStorageArea? area = null,
        string? configKey = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Area = area;
        ConfigKey = configKey;
    }
}

/// <summary>
/// Thrown when a file reference or path violates storage containment security
/// (path traversal, unauthorized absolute/UNC/drive-relative path, cross-area access,
/// or symlink/junction escape).
/// </summary>
public sealed class PersistentStorageSecurityException : UnauthorizedAccessException
{
    public PersistentStorageArea Area { get; }

    public PersistentStorageSecurityException(PersistentStorageArea area, string message)
        : base(message)
    {
        Area = area;
    }
}
