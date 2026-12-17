using System.ComponentModel;
using System.Text.Json;
using AlplaPortal.Application.Interfaces.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AlplaPortal.Infrastructure.Services.Storage;

/// <summary>
/// Deterministic, fail-closed implementation of <see cref="IPersistentStoragePathResolver"/>.
///
/// Key invariants:
/// 1. Resolution NEVER depends on Directory.Exists of alternative/legacy folders and NEVER uses CWD.
/// 2. In non-Development environments (Production, Test, Staging, etc.):
///    - AppConfig:AttachmentsStoragePath MUST be a fully-qualified local absolute path (no UNC, no drive-relative).
///    - Inherited relative defaults from appsettings.json (e.g. "data/attachments/suppliers") derive
///      deterministically from the configured absolute Attachments root so environment overrides work cleanly.
///    - Every independent storage root (Attachments AND any subarea configured outside Attachments) MUST already
///      exist (never silently created) AND MUST contain a valid .storage-environment.json matching the running environment.
///    - Cross-environment path patterns (e.g. TEST pointing to \Prod\ or PROD pointing to \Test\) are ALSO rejected
///      as defense-in-depth.
///    - Post-startup runtime checks verify that the independent root still exists, its marker still matches, and
///      neither the root nor any segment inside it has been replaced by a junction or symbolic link.
/// 3. In Development:
///    - Fully-qualified paths are used as-is; relative paths resolve deterministically from ContentRootPath
///      (stripping \src\... to repository root when running from src/backend/AlplaPortal.Api).
///    - Controlled creation of missing local directories is permitted.
///    - If .storage-environment.json is present, it is still validated against DEV.
/// 4. Every file/subdirectory resolution enforces strict path traversal, cross-area isolation (Attachments cannot
///    access subareas like suppliers/contracts/it-equipment/operations), and symlink/junction containment checks.
/// </summary>
public sealed class PersistentStoragePathResolver : IPersistentStoragePathResolver
{
    public const string EnvironmentMarkerFileName = ".storage-environment.json";

    private sealed record AreaDefinition(
        PersistentStorageArea Area,
        string ConfigKey,
        string DefaultRelativeSubpath,
        string DefaultAppsettingsRelativeValue);

    private static readonly AreaDefinition AttachmentsDef = new(
        PersistentStorageArea.Attachments,
        "AppConfig:AttachmentsStoragePath",
        string.Empty,
        "data/attachments");

    private static readonly AreaDefinition[] SubAreaDefinitions =
    {
        new(PersistentStorageArea.Suppliers, "AppConfig:SuppliersStoragePath", "suppliers", "data/attachments/suppliers"),
        new(PersistentStorageArea.ITEquipment, "ITEquipment:StoragePath", "it-equipment", "data/attachments/it-equipment"),
        new(PersistentStorageArea.Contracts, "AppConfig:ContractsStoragePath", "contracts", "data/attachments/contracts"),
        new(PersistentStorageArea.OperationsCardDesign, "AppConfig:OperationsCardDesignStoragePath", Path.Combine("operations", "card-design"), "data/attachments/operations/card-design"),
    };

    private static readonly char[] InvalidExtraPathChars = { '*', '?', '"', '<', '>', '|' };

    private readonly ILogger<PersistentStoragePathResolver> _logger;
    private readonly string _environmentName;
    private readonly string _normalizedEnvCode;
    private readonly bool _isDevelopment;
    private readonly Dictionary<PersistentStorageArea, string> _resolvedRoots = new();
    private readonly Dictionary<PersistentStorageArea, bool> _independentRoots = new();
    private readonly Dictionary<PersistentStorageArea, PersistentStorageAreaDiagnostics> _diagnostics = new();
    private readonly List<string> _configurationErrors = new();

    public PersistentStoragePathResolver(
        IWebHostEnvironment env,
        IConfiguration configuration,
        ILogger<PersistentStoragePathResolver>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(configuration);

        _logger = logger ?? NullLogger<PersistentStoragePathResolver>.Instance;
        _environmentName = string.IsNullOrWhiteSpace(env.EnvironmentName) ? "Unknown" : env.EnvironmentName.Trim();
        _isDevelopment = string.Equals(_environmentName, "Development", StringComparison.OrdinalIgnoreCase);

        var configuredEnvCode = configuration["AppEnvironment:Code"];
        _normalizedEnvCode = NormalizeEnvironmentCode(_isDevelopment ? "DEV" : (configuredEnvCode ?? _environmentName));

        InitializePaths(env.ContentRootPath, configuration);
    }

    /// <summary>
    /// Factory used exclusively by the backward-compatible 4-arg AttachmentsController constructor
    /// for existing unit tests that mock IWebHostEnvironment without setting EnvironmentName.
    /// Preserves ALL resolver security protections (traversal, cross-area, symlink/junction, fail-closed).
    /// If EnvironmentName is explicitly set to a non-Development value, non-Development rules apply in full.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static PersistentStoragePathResolver CreateForLegacyUnitTests(
        IWebHostEnvironment env,
        IConfiguration configuration)
    {
        var effectiveEnvName = string.IsNullOrWhiteSpace(env.EnvironmentName)
            ? "Development"
            : env.EnvironmentName.Trim();

        // If the caller explicitly set a non-Development environment, do NOT relax anything.
        if (!string.Equals(effectiveEnvName, "Development", StringComparison.OrdinalIgnoreCase))
        {
            return new PersistentStoragePathResolver(env, configuration);
        }

        var contentRoot = string.IsNullOrWhiteSpace(env.ContentRootPath)
            ? Path.GetTempPath()
            : env.ContentRootPath;

        var configuredAttachments = configuration["AppConfig:AttachmentsStoragePath"];
        var baseDir = !string.IsNullOrWhiteSpace(configuredAttachments) && IsFullyQualifiedLocalPath(configuredAttachments)
            ? configuredAttachments
            : Path.GetFullPath(Path.Combine(contentRoot, "data", "attachments"));

        var inMemConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppConfig:AttachmentsStoragePath"] = baseDir,
                ["AppConfig:SuppliersStoragePath"] = Path.Combine(baseDir, "suppliers"),
                ["ITEquipment:StoragePath"] = Path.Combine(baseDir, "it-equipment"),
                ["AppConfig:ContractsStoragePath"] = Path.Combine(baseDir, "contracts"),
                ["AppConfig:OperationsCardDesignStoragePath"] = Path.Combine(baseDir, "operations", "card-design"),
            })
            .Build();

        var testEnv = new SimpleWebHostEnvironment
        {
            EnvironmentName = effectiveEnvName,
            ContentRootPath = contentRoot
        };

        return new PersistentStoragePathResolver(testEnv, inMemConfig);
    }

    private sealed class SimpleWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "AlplaPortal.Api";
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = null!;
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private void InitializePaths(string contentRootPath, IConfiguration configuration)
    {
        var devBaseRoot = ComputeDeterministicDevBaseRoot(contentRootPath);

        // 1. Resolve root area (Attachments)
        var rawAttachments = configuration[AttachmentsDef.ConfigKey];
        if (!TryResolveRootPath(rawAttachments, AttachmentsDef.ConfigKey, devBaseRoot, out var attachmentsRoot, out var attachmentsSource, out var attachmentsError))
        {
            _configurationErrors.Add(attachmentsError!);
        }

        _independentRoots[PersistentStorageArea.Attachments] = true;
        _diagnostics[PersistentStorageArea.Attachments] = new PersistentStorageAreaDiagnostics
        {
            Area = PersistentStorageArea.Attachments,
            ConfigKey = AttachmentsDef.ConfigKey,
            RawConfiguredValue = rawAttachments,
            ResolvedPath = attachmentsRoot ?? string.Empty,
            ResolutionSource = attachmentsSource,
            IsIndependentRoot = true,
            Error = attachmentsError
        };

        if (attachmentsRoot is not null)
        {
            _resolvedRoots[PersistentStorageArea.Attachments] = attachmentsRoot;
        }

        // 2. Resolve subareas deterministically
        foreach (var def in SubAreaDefinitions)
        {
            var rawVal = configuration[def.ConfigKey];
            string? resolved = null;
            string source = "Invalid";
            string? error = null;

            if (attachmentsRoot is null && string.IsNullOrWhiteSpace(rawVal))
            {
                error = $"Cannot derive '{def.ConfigKey}' because '{AttachmentsDef.ConfigKey}' is invalid.";
            }
            else
            {
                TryResolveSubAreaPath(def, rawVal, attachmentsRoot, devBaseRoot, out resolved, out source, out error);
            }

            if (error is not null)
            {
                _configurationErrors.Add(error);
            }

            bool isIndependent = resolved is not null
                && (attachmentsRoot is null || !IsStrictlyInside(resolved, attachmentsRoot));

            _independentRoots[def.Area] = isIndependent;
            _diagnostics[def.Area] = new PersistentStorageAreaDiagnostics
            {
                Area = def.Area,
                ConfigKey = def.ConfigKey,
                RawConfiguredValue = rawVal,
                ResolvedPath = resolved ?? string.Empty,
                ResolutionSource = source,
                IsIndependentRoot = isIndependent,
                Error = error
            };

            if (resolved is not null)
            {
                _resolvedRoots[def.Area] = resolved;
            }
        }

        // 3. Validate cross-area non-overlap invariants
        ValidateAreaIsolation();

        // 4. Validate environment path safety in non-Development (defense-in-depth alongside mandatory marker)
        if (!_isDevelopment)
        {
            ValidateCrossEnvironmentPathSafety();
        }
    }

    private bool TryResolveRootPath(
        string? rawValue,
        string configKey,
        string devBaseRoot,
        out string? resolvedPath,
        out string source,
        out string? error)
    {
        resolvedPath = null;
        source = "Invalid";
        error = null;

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            if (_isDevelopment)
            {
                resolvedPath = NormalizeDirectoryPath(Path.GetFullPath(Path.Combine(devBaseRoot, AttachmentsDef.DefaultAppsettingsRelativeValue)));
                source = "DevelopmentDefault";
                return true;
            }

            error = $"[{_environmentName}] Storage configuration '{configKey}' is missing or empty. " +
                    "Non-Development environments require an explicit, fully-qualified local absolute path (e.g. D:\\AlplaPortalData\\Prod\\attachments).";
            return false;
        }

        var trimmed = rawValue.Trim();
        if (!ValidatePathSyntax(trimmed, configKey, out error))
            return false;

        if (IsUncOrDevicePath(trimmed))
        {
            error = $"[{_environmentName}] Storage configuration '{configKey}' uses an unauthorized UNC or device path: '{trimmed}'.";
            return false;
        }

        if (IsDriveRelativePath(trimmed))
        {
            error = $"[{_environmentName}] Storage configuration '{configKey}' uses an invalid drive-relative path: '{trimmed}'.";
            return false;
        }

        if (IsFullyQualifiedLocalPath(trimmed))
        {
            if (ContainsTraversalSegment(trimmed))
            {
                error = $"[{_environmentName}] Storage configuration '{configKey}' contains path traversal segments ('..'): '{trimmed}'.";
                return false;
            }

            var full = NormalizeDirectoryPath(Path.GetFullPath(trimmed));
            if (IsDriveRoot(full))
            {
                error = $"[{_environmentName}] Storage configuration '{configKey}' cannot point to a drive root ('{full}').";
                return false;
            }

            resolvedPath = full;
            source = "ExplicitAbsoluteConfig";
            return true;
        }

        // Relative path
        if (!_isDevelopment)
        {
            error = $"[{_environmentName}] Storage configuration '{configKey}' is relative ('{trimmed}'). " +
                    "Non-Development environments require a fully-qualified local absolute path. Silent fallback is disabled.";
            return false;
        }

        if (ContainsTraversalSegment(trimmed))
        {
            error = $"[{_environmentName}] Storage configuration '{configKey}' contains path traversal segments ('..'): '{trimmed}'.";
            return false;
        }

        resolvedPath = NormalizeDirectoryPath(Path.GetFullPath(Path.Combine(devBaseRoot, trimmed)));
        source = "DevelopmentRelativeConfig";
        return true;
    }

    private bool TryResolveSubAreaPath(
        AreaDefinition def,
        string? rawValue,
        string? attachmentsRoot,
        string devBaseRoot,
        out string? resolvedPath,
        out string source,
        out string? error)
    {
        resolvedPath = null;
        source = "Invalid";
        error = null;

        // Case 1: Empty/missing -> derive deterministically from Attachments root
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            if (attachmentsRoot is null)
            {
                error = $"[{_environmentName}] Cannot derive '{def.ConfigKey}' because '{AttachmentsDef.ConfigKey}' is invalid.";
                return false;
            }

            resolvedPath = NormalizeDirectoryPath(Path.GetFullPath(Path.Combine(attachmentsRoot, def.DefaultRelativeSubpath)));
            source = "DerivedFromAttachmentsRoot";
            return true;
        }

        var trimmed = rawValue.Trim();
        if (!ValidatePathSyntax(trimmed, def.ConfigKey, out error))
            return false;

        if (IsUncOrDevicePath(trimmed))
        {
            error = $"[{_environmentName}] Storage configuration '{def.ConfigKey}' uses an unauthorized UNC or device path: '{trimmed}'.";
            return false;
        }

        if (IsDriveRelativePath(trimmed))
        {
            error = $"[{_environmentName}] Storage configuration '{def.ConfigKey}' uses an invalid drive-relative path: '{trimmed}'.";
            return false;
        }

        // Case 2: Explicit fully-qualified local absolute path
        if (IsFullyQualifiedLocalPath(trimmed))
        {
            if (ContainsTraversalSegment(trimmed))
            {
                error = $"[{_environmentName}] Storage configuration '{def.ConfigKey}' contains path traversal segments ('..'): '{trimmed}'.";
                return false;
            }

            var full = NormalizeDirectoryPath(Path.GetFullPath(trimmed));
            if (IsDriveRoot(full))
            {
                error = $"[{_environmentName}] Storage configuration '{def.ConfigKey}' cannot point to a drive root ('{full}').";
                return false;
            }

            resolvedPath = full;
            source = "ExplicitAbsoluteConfig";
            return true;
        }

        // Case 3: Relative path inherited from appsettings.json default convention
        var normalizedRel = trimmed.Replace('\\', '/').TrimStart('/').TrimEnd('/');
        if (string.Equals(normalizedRel, def.DefaultAppsettingsRelativeValue, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedRel, def.DefaultRelativeSubpath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            if (attachmentsRoot is null)
            {
                error = $"[{_environmentName}] Cannot derive '{def.ConfigKey}' ('{trimmed}') because '{AttachmentsDef.ConfigKey}' is invalid.";
                return false;
            }

            resolvedPath = NormalizeDirectoryPath(Path.GetFullPath(Path.Combine(attachmentsRoot, def.DefaultRelativeSubpath)));
            source = "DerivedFromAttachmentsRoot(InheritedDefault)";
            return true;
        }

        // Case 4: Custom relative path
        if (ContainsTraversalSegment(trimmed))
        {
            error = $"[{_environmentName}] Storage configuration '{def.ConfigKey}' contains path traversal segments ('..'): '{trimmed}'.";
            return false;
        }

        if (!_isDevelopment)
        {
            error = $"[{_environmentName}] Storage configuration '{def.ConfigKey}' uses a non-default relative path ('{trimmed}'). " +
                    "Non-Development environments require a fully-qualified local absolute path or the standard subarea derivation from AttachmentsStoragePath.";
            return false;
        }

        resolvedPath = NormalizeDirectoryPath(Path.GetFullPath(Path.Combine(devBaseRoot, trimmed)));
        source = "DevelopmentRelativeConfig";
        return true;
    }

    private void ValidateAreaIsolation()
    {
        if (!_resolvedRoots.TryGetValue(PersistentStorageArea.Attachments, out var attachmentsRoot))
            return;

        foreach (var def in SubAreaDefinitions)
        {
            if (!_resolvedRoots.TryGetValue(def.Area, out var subRoot))
                continue;

            if (string.Equals(subRoot, attachmentsRoot, StringComparison.OrdinalIgnoreCase))
            {
                _configurationErrors.Add(
                    $"Storage area overlap violation: '{def.Area}' ({subRoot}) cannot be identical to 'Attachments' root ({attachmentsRoot}).");
            }
            else if (IsPathInsideOrEqual(attachmentsRoot, subRoot))
            {
                _configurationErrors.Add(
                    $"Storage area overlap violation: 'Attachments' root ({attachmentsRoot}) cannot be nested inside subarea '{def.Area}' ({subRoot}).");
            }
        }

        for (int i = 0; i < SubAreaDefinitions.Length; i++)
        {
            var a = SubAreaDefinitions[i].Area;
            if (!_resolvedRoots.TryGetValue(a, out var pathA)) continue;

            for (int j = i + 1; j < SubAreaDefinitions.Length; j++)
            {
                var b = SubAreaDefinitions[j].Area;
                if (!_resolvedRoots.TryGetValue(b, out var pathB)) continue;

                if (IsPathInsideOrEqual(pathA, pathB) || IsPathInsideOrEqual(pathB, pathA))
                {
                    _configurationErrors.Add(
                        $"Storage area overlap violation: '{a}' ({pathA}) and '{b}' ({pathB}) overlap. Each module must have a disjoint storage directory.");
                }
            }
        }
    }

    private void ValidateCrossEnvironmentPathSafety()
    {
        foreach (var (area, path) in _resolvedRoots)
        {
            var normalized = "/" + path.Replace('\\', '/').Trim('/') + "/";
            if (_normalizedEnvCode == "TEST" && normalized.Contains("/prod/", StringComparison.OrdinalIgnoreCase))
            {
                _configurationErrors.Add(
                    $"Cross-environment isolation violation: TEST environment cannot use a path containing '/Prod/' for area '{area}' ('{path}').");
            }
            else if (_normalizedEnvCode == "PROD" && normalized.Contains("/test/", StringComparison.OrdinalIgnoreCase))
            {
                _configurationErrors.Add(
                    $"Cross-environment isolation violation: PROD environment cannot use a path containing '/Test/' for area '{area}' ('{path}').");
            }
        }
    }

    public string GetRootPath(PersistentStorageArea area)
    {
        EnsureConfigurationValid(area);
        return _resolvedRoots[area];
    }

    public string ResolveSubdirectoryPath(PersistentStorageArea area, params string[] segments)
    {
        EnsureConfigurationValid(area);
        EnsureRuntimeRootIntegrity(area);

        if (segments is null || segments.Length == 0)
            throw new PersistentStorageSecurityException(area, "Subdirectory segments cannot be empty.");

        var root = _resolvedRoots[area];

        var sanitizedSegments = new List<string>(segments.Length);
        foreach (var seg in segments)
        {
            if (string.IsNullOrWhiteSpace(seg))
                throw new PersistentStorageSecurityException(area, "Subdirectory segment cannot be null or whitespace.");

            var trimmed = seg.Trim();
            if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed == "." || trimmed == ".." || trimmed.IndexOfAny(InvalidExtraPathChars) >= 0)
                throw new PersistentStorageSecurityException(area, $"Invalid subdirectory segment '{seg}' for area '{area}'.");

            sanitizedSegments.Add(trimmed);
        }

        var combined = Path.GetFullPath(Path.Combine(new[] { root }.Concat(sanitizedSegments).ToArray()));
        EnsureContainmentAndNoSymlinkEscape(area, root, combined, checkCrossArea: true);
        return combined;
    }

    public string ResolveFilePath(PersistentStorageArea area, string storedReference)
    {
        EnsureConfigurationValid(area);
        EnsureRuntimeRootIntegrity(area);

        if (string.IsNullOrWhiteSpace(storedReference))
            throw new PersistentStorageSecurityException(area, $"Storage reference cannot be empty for area '{area}'.");

        var trimmed = storedReference.Trim();

        if (trimmed.Any(char.IsControl) || trimmed.IndexOfAny(InvalidExtraPathChars) >= 0)
            throw new PersistentStorageSecurityException(area, $"Storage reference contains invalid characters for area '{area}'.");

        if (IsUncOrDevicePath(trimmed) || IsDriveRelativePath(trimmed) || IsFullyQualifiedLocalPath(trimmed) || Path.IsPathRooted(trimmed))
            throw new PersistentStorageSecurityException(area, $"Storage reference must be relative and cannot be rooted or UNC: '{storedReference}'.");

        var normalized = NormalizeLegacyReference(area, trimmed);

        if (string.IsNullOrWhiteSpace(normalized))
            throw new PersistentStorageSecurityException(area, $"Normalized storage reference is empty for area '{area}'.");

        if (ContainsTraversalSegment(normalized))
            throw new PersistentStorageSecurityException(area, $"Path traversal detected in storage reference '{storedReference}' for area '{area}'.");

        var root = _resolvedRoots[area];
        var combined = Path.GetFullPath(Path.Combine(root, normalized));

        if (string.Equals(NormalizeDirectoryPath(combined), root, StringComparison.OrdinalIgnoreCase))
            throw new PersistentStorageSecurityException(area, $"Storage reference '{storedReference}' resolves to the area root directory itself.");

        EnsureContainmentAndNoSymlinkEscape(area, root, combined, checkCrossArea: true);
        return combined;
    }

    /// <summary>
    /// Runtime fail-closed guard executed on every file/subdirectory resolution:
    /// - In non-Development, verifies the governing independent root still exists (never recreated)
    ///   and its .storage-environment.json marker still matches the running environment.
    /// - In ALL environments, verifies that neither the governing root nor the area directory
    ///   was replaced with a symlink/junction after startup.
    /// </summary>
    private void EnsureRuntimeRootIntegrity(PersistentStorageArea area)
    {
        var governingRoot = GetGoverningIndependentRoot(area);
        var areaRoot = _resolvedRoots[area];

        if (!_isDevelopment)
        {
            if (!Directory.Exists(governingRoot))
            {
                _logger.LogCritical(
                    "RUNTIME STORAGE FAILURE: Governing storage root '{Root}' for area '{Area}' is missing or unavailable in environment '{Env}'. Failing closed.",
                    governingRoot, area, _environmentName);
                throw new PersistentStorageConfigurationException(
                    $"[{_environmentName}] Storage root '{governingRoot}' for area '{area}' does not exist or became unavailable after startup. " +
                    "Silent recreation and fallback are disabled.",
                    area);
            }

            if (!ValidateEnvironmentMarker(governingRoot, area, requireMarker: true, out _, out _, out var markerErr))
            {
                _logger.LogCritical(
                    "RUNTIME STORAGE IDENTITY FAILURE: {Error}", markerErr);
                throw new PersistentStorageConfigurationException(markerErr!, area);
            }
        }
        else if (Directory.Exists(governingRoot))
        {
            // Even in Development, if a marker file IS present (e.g. accidental pointing to PROD/TEST), reject mismatch!
            if (!ValidateEnvironmentMarker(governingRoot, area, requireMarker: false, out _, out _, out var markerErr))
            {
                throw new PersistentStorageConfigurationException(markerErr!, area);
            }
        }

        // Detect post-startup symlink/junction replacement of the governing root or area directory
        if (Directory.Exists(governingRoot) && new DirectoryInfo(governingRoot).LinkTarget is not null)
        {
            throw new PersistentStorageSecurityException(
                area,
                $"Governing storage root '{governingRoot}' for area '{area}' is a symbolic link or directory junction.");
        }

        if (!string.Equals(governingRoot, areaRoot, StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(areaRoot)
            && new DirectoryInfo(areaRoot).LinkTarget is not null)
        {
            throw new PersistentStorageSecurityException(
                area,
                $"Storage area root '{areaRoot}' for area '{area}' is a symbolic link or directory junction.");
        }
    }

    private string GetGoverningIndependentRoot(PersistentStorageArea area)
    {
        if (_independentRoots.TryGetValue(area, out var isIndep) && isIndep)
            return _resolvedRoots[area];
        return _resolvedRoots[PersistentStorageArea.Attachments];
    }

    private static string NormalizeLegacyReference(PersistentStorageArea area, string rawReference)
    {
        var slashNormalized = rawReference.Replace('\\', '/').Trim();

        switch (area)
        {
            case PersistentStorageArea.Suppliers:
                if (slashNormalized.StartsWith("suppliers/", StringComparison.OrdinalIgnoreCase))
                    slashNormalized = slashNormalized["suppliers/".Length..];
                break;

            case PersistentStorageArea.Contracts:
                if (slashNormalized.StartsWith("data/attachments/contracts/", StringComparison.OrdinalIgnoreCase))
                    slashNormalized = slashNormalized["data/attachments/contracts/".Length..];
                else if (slashNormalized.StartsWith("contracts/", StringComparison.OrdinalIgnoreCase))
                    slashNormalized = slashNormalized["contracts/".Length..];
                break;

            case PersistentStorageArea.ITEquipment:
                if (slashNormalized.StartsWith("data/attachments/it-equipment/", StringComparison.OrdinalIgnoreCase))
                    slashNormalized = slashNormalized["data/attachments/it-equipment/".Length..];
                else if (slashNormalized.StartsWith("it-equipment/", StringComparison.OrdinalIgnoreCase))
                    slashNormalized = slashNormalized["it-equipment/".Length..];
                break;

            case PersistentStorageArea.OperationsCardDesign:
                if (slashNormalized.StartsWith("data/attachments/operations/card-design/", StringComparison.OrdinalIgnoreCase))
                    slashNormalized = slashNormalized["data/attachments/operations/card-design/".Length..];
                break;
        }

        return slashNormalized.Replace('/', Path.DirectorySeparatorChar);
    }

    private void EnsureContainmentAndNoSymlinkEscape(
        PersistentStorageArea area,
        string root,
        string fullTargetPath,
        bool checkCrossArea)
    {
        // 1. Strict prefix containment with directory separator
        if (!IsStrictlyInside(fullTargetPath, root))
        {
            throw new PersistentStorageSecurityException(
                area,
                $"Resolved path '{fullTargetPath}' escapes authorized storage root '{root}' for area '{area}'.");
        }

        // 2. Cross-area isolation: Attachments area must NEVER access subarea directories
        if (checkCrossArea && area == PersistentStorageArea.Attachments)
        {
            foreach (var def in SubAreaDefinitions)
            {
                if (_resolvedRoots.TryGetValue(def.Area, out var subRoot) && IsPathInsideOrEqual(fullTargetPath, subRoot))
                {
                    throw new PersistentStorageSecurityException(
                        area,
                        $"Cross-area access denied: area 'Attachments' cannot access path inside '{def.Area}' ('{subRoot}').");
                }
            }
        }

        // 3. Symlink / Junction / ReparsePoint escape check on the area root itself and every segment inside it (evaluated dynamically on every call)
        if (Directory.Exists(root) && new DirectoryInfo(root).LinkTarget is not null)
        {
            throw new PersistentStorageSecurityException(
                area,
                $"Storage area root '{root}' for area '{area}' is a symbolic link or directory junction.");
        }

        var relativePart = Path.GetRelativePath(root, fullTargetPath);
        var parts = relativePart.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        var current = root;

        for (int i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            if (Directory.Exists(current))
            {
                var di = new DirectoryInfo(current);
                if (di.LinkTarget is not null)
                {
                    throw new PersistentStorageSecurityException(
                        area,
                        $"Symbolic link or directory junction detected inside storage area '{area}': '{current}'.");
                }
            }
            else if (File.Exists(current))
            {
                var fi = new FileInfo(current);
                if (fi.LinkTarget is not null)
                {
                    throw new PersistentStorageSecurityException(
                        area,
                        $"Symbolic link detected inside storage area '{area}': '{current}'.");
                }
            }
        }

        // 4. Canonical target verification (dynamically resolved to catch post-startup changes)
        var canonicalRoot = ResolveCanonicalDirectoryPath(root);
        if (!string.Equals(root, canonicalRoot, StringComparison.OrdinalIgnoreCase))
        {
            var canonicalTarget = Path.GetFullPath(Path.Combine(canonicalRoot, relativePart));
            if (!IsStrictlyInside(canonicalTarget, canonicalRoot))
            {
                throw new PersistentStorageSecurityException(
                    area,
                    $"Canonical target '{canonicalTarget}' escapes canonical root '{canonicalRoot}' for area '{area}'.");
            }
        }
    }

    private bool ValidateEnvironmentMarker(
        string rootPath,
        PersistentStorageArea area,
        bool requireMarker,
        out bool markerPresent,
        out string? markerEnv,
        out string? error)
    {
        markerPresent = false;
        markerEnv = null;
        error = null;

        var markerPath = Path.Combine(rootPath, EnvironmentMarkerFileName);
        if (!File.Exists(markerPath))
        {
            if (requireMarker)
            {
                error = $"[{_environmentName}] Mandatory storage environment marker '{markerPath}' is missing for root of area '{area}'. " +
                        $"Provision '{EnvironmentMarkerFileName}' with {{\"environment\":\"{_normalizedEnvCode}\"}} before starting.";
                return false;
            }
            return true;
        }

        markerPresent = true;
        try
        {
            // Refuse symlinked marker file
            if (new FileInfo(markerPath).LinkTarget is not null)
            {
                error = $"[{_environmentName}] Storage environment marker '{markerPath}' cannot be a symbolic link.";
                return false;
            }

            var json = File.ReadAllText(markerPath);
            using var doc = JsonDocument.Parse(json);
            var markerEnvRaw = doc.RootElement.TryGetProperty("environment", out var envProp) ? envProp.GetString() : null;
            markerEnv = NormalizeEnvironmentCode(markerEnvRaw ?? string.Empty);

            if (string.IsNullOrWhiteSpace(markerEnv) ||
                !string.Equals(markerEnv, _normalizedEnvCode, StringComparison.OrdinalIgnoreCase))
            {
                error = $"[{_environmentName}] Storage environment identity mismatch at '{rootPath}' (area '{area}')! " +
                        $"Marker '{EnvironmentMarkerFileName}' declares '{markerEnvRaw ?? "(empty)"}', " +
                        $"but this instance is running as '{_normalizedEnvCode}' ({_environmentName}).";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"[{_environmentName}] Failed to read/parse storage marker '{markerPath}': {ex.Message}";
            return false;
        }
    }

    public PersistentStorageHealthReport ValidateAllAreas(bool ensureDirectoriesAndProbeWrite = true)
    {
        var report = new PersistentStorageHealthReport
        {
            EnvironmentName = _environmentName,
            NormalizedEnvironmentCode = _normalizedEnvCode,
            IsDevelopment = _isDevelopment
        };

        foreach (var err in _configurationErrors)
        {
            report.Errors.Add(err);
        }

        if (report.Errors.Count > 0)
        {
            foreach (var kv in _diagnostics)
                report.Areas[kv.Key] = kv.Value;
            return report;
        }

        var attachmentsRoot = _resolvedRoots[PersistentStorageArea.Attachments];

        foreach (var area in Enum.GetValues<PersistentStorageArea>())
        {
            var path = _resolvedRoots[area];
            bool isIndependent = _independentRoots[area];
            bool exists = Directory.Exists(path);
            bool writable = false;
            bool markerPresent = false;
            string? markerEnv = null;
            string? areaError = null;

            // 1. Existence check (Non-Dev: independent roots MUST already exist — NEVER silently created!)
            if (!exists)
            {
                if (_isDevelopment && ensureDirectoriesAndProbeWrite)
                {
                    try
                    {
                        Directory.CreateDirectory(path);
                        exists = true;
                    }
                    catch (Exception ex)
                    {
                        areaError = $"[Development] Failed to create local storage directory for '{area}' at '{path}': {ex.Message}";
                    }
                }
                else if (!_isDevelopment)
                {
                    if (!isIndependent && ensureDirectoriesAndProbeWrite && Directory.Exists(attachmentsRoot))
                    {
                        try
                        {
                            Directory.CreateDirectory(path);
                            exists = true;
                        }
                        catch (Exception ex)
                        {
                            areaError = $"[{_environmentName}] Failed to ensure subarea directory '{area}' at '{path}': {ex.Message}";
                        }
                    }
                    else
                    {
                        areaError = $"[{_environmentName}] Pre-provisioned independent storage root for '{area}' does not exist: '{path}'. " +
                                    "Silent root creation and fallback are disabled in non-Development environments.";
                    }
                }
            }

            // 2. Symlink/Junction check on the area root itself
            if (exists && areaError is null && new DirectoryInfo(path).LinkTarget is not null)
            {
                areaError = $"[{_environmentName}] Storage root for '{area}' at '{path}' cannot be a symbolic link or directory junction.";
            }

            // 3. Mandatory environment marker validation on EVERY independent root in non-Development
            //    (and validated whenever present in Development)
            if (exists && areaError is null && isIndependent)
            {
                if (!ValidateEnvironmentMarker(path, area, requireMarker: !_isDevelopment, out markerPresent, out markerEnv, out var markerErr))
                {
                    areaError = markerErr;
                }

                if (area == PersistentStorageArea.Attachments)
                {
                    report.MarkerFilePresent = markerPresent;
                    report.MarkerEnvironment = markerEnv;
                }
            }

            // 4. Write/delete permission probe
            if (exists && areaError is null && ensureDirectoriesAndProbeWrite)
            {
                if (!ProbeWritePermission(path, out var probeError))
                {
                    areaError = $"[{_environmentName}] Insufficient read/write/delete permissions for '{area}' at '{path}': {probeError}";
                }
                else
                {
                    writable = true;
                }
            }

            if (areaError is not null)
            {
                report.Errors.Add(areaError);
            }

            UpdateAreaDiagnostic(report, area, exists, writable, markerPresent, markerEnv, areaError);
        }

        return report;
    }

    public bool IsAreaHealthy(PersistentStorageArea area, out string? error)
    {
        error = null;
        if (_configurationErrors.Count > 0)
        {
            error = string.Join(" | ", _configurationErrors);
            return false;
        }

        if (!_resolvedRoots.TryGetValue(area, out var path) || string.IsNullOrWhiteSpace(path))
        {
            error = $"Storage area '{area}' is not resolved.";
            return false;
        }

        var governingRoot = GetGoverningIndependentRoot(area);
        if (!Directory.Exists(governingRoot))
        {
            error = $"Governing storage root '{governingRoot}' for area '{area}' does not exist.";
            return false;
        }

        if (!Directory.Exists(path))
        {
            error = $"Storage directory for area '{area}' does not exist: '{path}'.";
            return false;
        }

        if (new DirectoryInfo(governingRoot).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null)
        {
            error = $"Storage directory for area '{area}' is a symbolic link or directory junction.";
            return false;
        }

        if (!ValidateEnvironmentMarker(governingRoot, area, requireMarker: !_isDevelopment, out _, out _, out var markerErr))
        {
            error = markerErr;
            return false;
        }

        return true;
    }

    public IReadOnlyDictionary<PersistentStorageArea, PersistentStorageAreaDiagnostics> GetDiagnostics()
    {
        return _diagnostics;
    }

    private void UpdateAreaDiagnostic(
        PersistentStorageHealthReport report,
        PersistentStorageArea area,
        bool exists,
        bool isWritable,
        bool markerPresent,
        string? markerEnv,
        string? error)
    {
        var existing = _diagnostics[area];
        var updated = new PersistentStorageAreaDiagnostics
        {
            Area = existing.Area,
            ConfigKey = existing.ConfigKey,
            RawConfiguredValue = existing.RawConfiguredValue,
            ResolvedPath = existing.ResolvedPath,
            ResolutionSource = existing.ResolutionSource,
            IsIndependentRoot = existing.IsIndependentRoot,
            MarkerFilePresent = markerPresent,
            MarkerEnvironment = markerEnv,
            Exists = exists,
            IsWritable = isWritable,
            Error = error ?? existing.Error
        };
        _diagnostics[area] = updated;
        report.Areas[area] = updated;
    }

    private void EnsureConfigurationValid(PersistentStorageArea area)
    {
        if (_configurationErrors.Count > 0)
        {
            var key = _diagnostics.TryGetValue(area, out var d) ? d.ConfigKey : null;
            throw new PersistentStorageConfigurationException(
                $"Persistent storage configuration is invalid: {string.Join(" | ", _configurationErrors)}",
                area,
                key);
        }

        if (!_resolvedRoots.ContainsKey(area))
        {
            throw new PersistentStorageConfigurationException(
                $"Persistent storage area '{area}' could not be resolved.",
                area);
        }
    }

    private static bool ProbeWritePermission(string directoryPath, out string? error)
    {
        error = null;
        var probeFile = Path.Combine(directoryPath, $".storage-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.WriteByte(0x01);
            }
            File.Delete(probeFile);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            try { if (File.Exists(probeFile)) File.Delete(probeFile); } catch { /* best effort */ }
            return false;
        }
    }

    private static string ComputeDeterministicDevBaseRoot(string contentRootPath)
    {
        if (string.IsNullOrWhiteSpace(contentRootPath))
            throw new PersistentStorageConfigurationException("IWebHostEnvironment.ContentRootPath is null or empty.");

        var normalized = NormalizeDirectoryPath(Path.GetFullPath(contentRootPath));
        var srcToken = $"{Path.DirectorySeparatorChar}src{Path.DirectorySeparatorChar}";
        var idx = normalized.IndexOf(srcToken, StringComparison.OrdinalIgnoreCase);
        if (idx > 0)
            return NormalizeDirectoryPath(normalized[..idx]);

        return normalized;
    }

    private static bool ValidatePathSyntax(string path, string configKey, out string? error)
    {
        error = null;
        if (path.Any(char.IsControl))
        {
            error = $"Storage configuration '{configKey}' contains control characters.";
            return false;
        }

        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || path.IndexOfAny(InvalidExtraPathChars) >= 0)
        {
            error = $"Storage configuration '{configKey}' contains invalid path characters: '{path}'.";
            return false;
        }

        return true;
    }

    internal static bool IsUncOrDevicePath(string path)
        => path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    internal static bool IsDriveRelativePath(string path)
    {
        if ((path.StartsWith('\\') || path.StartsWith('/')) && !IsUncOrDevicePath(path))
            return true;

        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
        {
            if (path.Length == 2 || (path[2] != '\\' && path[2] != '/'))
                return true;
        }

        return false;
    }

    internal static bool IsFullyQualifiedLocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (IsUncOrDevicePath(path) || IsDriveRelativePath(path)) return false;

        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
            return Path.IsPathFullyQualified(path);

        if (!OperatingSystem.IsWindows())
            return Path.IsPathFullyQualified(path);

        return false;
    }

    private static bool ContainsTraversalSegment(string path)
        => path.Split(new[] { '\\', '/' }, StringSplitOptions.None).Any(s => s == "..");

    private static bool IsDriveRoot(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return false;
        return string.Equals(
            fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeDirectoryPath(string fullPath)
    {
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            return trimmed + Path.DirectorySeparatorChar;
        return trimmed;
    }

    private static string ResolveCanonicalDirectoryPath(string fullPath)
    {
        try
        {
            if (Directory.Exists(fullPath))
            {
                var di = new DirectoryInfo(fullPath);
                var resolved = di.ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is not null)
                    return NormalizeDirectoryPath(resolved.FullName);
            }
        }
        catch
        {
            // Fallback to normalized fullPath if link resolution is unavailable
        }
        return NormalizeDirectoryPath(fullPath);
    }

    private static bool IsStrictlyInside(string candidatePath, string rootPath)
    {
        var normalizedRoot = NormalizeDirectoryPath(rootPath);
        var rootWithSep = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        var normalizedCandidate = Path.GetFullPath(candidatePath);
        return normalizedCandidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPathInsideOrEqual(string candidatePath, string rootPath)
    {
        var normalizedRoot = NormalizeDirectoryPath(rootPath);
        var normalizedCandidate = NormalizeDirectoryPath(Path.GetFullPath(candidatePath));
        if (string.Equals(normalizedCandidate, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            return true;
        return IsStrictlyInside(normalizedCandidate, normalizedRoot);
    }

    internal static string NormalizeEnvironmentCode(string raw)
    {
        var v = (raw ?? string.Empty).Trim().ToUpperInvariant();
        return v switch
        {
            "PRODUCTION" or "PROD" => "PROD",
            "TEST" or "TESTING" or "QA" => "TEST",
            "STAGING" or "STAGE" => "STAGING",
            "DEVELOPMENT" or "DEV" => "DEV",
            _ => v
        };
    }
}
