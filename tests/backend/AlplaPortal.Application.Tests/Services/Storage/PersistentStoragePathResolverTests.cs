using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using AlplaPortal.Api.Controllers;
using AlplaPortal.Application.DTOs.Extraction;
using AlplaPortal.Application.Interfaces;
using AlplaPortal.Application.Interfaces.Contracts;
using AlplaPortal.Application.Interfaces.Extraction;
using AlplaPortal.Application.Interfaces.Storage;
using AlplaPortal.Application.Models.Configuration;
using AlplaPortal.Domain.Constants;
using AlplaPortal.Domain.Entities;
using AlplaPortal.Infrastructure.Data;
using AlplaPortal.Infrastructure.Helpers;
using AlplaPortal.Infrastructure.Logging;
using AlplaPortal.Infrastructure.Services.Contracts;
using AlplaPortal.Infrastructure.Services.Operations;
using AlplaPortal.Infrastructure.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace AlplaPortal.Application.Tests.Services.Storage;

public class PersistentStoragePathResolverTests : IDisposable
{
    private readonly string _tempRoot;

    public PersistentStoragePathResolverTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "alpla-hotfix-storage-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp scratch directory
        }
    }

    private static IWebHostEnvironment MakeEnv(string environmentName, string contentRoot)
    {
        var mock = new Mock<IWebHostEnvironment>();
        mock.Setup(e => e.EnvironmentName).Returns(environmentName);
        mock.Setup(e => e.ContentRootPath).Returns(contentRoot);
        return mock.Object;
    }

    private static IConfiguration MakeConfig(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static void WriteMarker(string rootDir, string environmentCode)
    {
        Directory.CreateDirectory(rootDir);
        File.WriteAllText(
            Path.Combine(rootDir, PersistentStoragePathResolver.EnvironmentMarkerFileName),
            $"{{\"environment\":\"{environmentCode}\"}}");
    }

    private static ApplicationDbContext MakeInMemoryDb()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("hotfix-storage-test-" + Guid.NewGuid().ToString("N"))
            .Options;
        return new ApplicationDbContext(options);
    }

    private static IFormFile MakeFormFile(string fileName, string content, string contentType = "application/pdf")
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var stream = new MemoryStream(bytes);
        return new FormFile(stream, 0, bytes.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetDir)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetDir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(5000);
        Assert.Equal(0, proc.ExitCode);
    }

    // ─── 1. Non-Dev: Valid pre-provisioned root + mandatory marker + inherited appsettings.json defaults ───

    [Fact]
    public void NonDev_ValidPreProvisionedRoot_WithMarkerAndInheritedDefaults_DerivesAllSubareasDeterministically()
    {
        var contentRoot = Path.Combine(_tempRoot, "iis-api");
        Directory.CreateDirectory(contentRoot);

        var prodRoot = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        WriteMarker(prodRoot, "PROD");

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = prodRoot,
            ["AppConfig:SuppliersStoragePath"] = "data/attachments/suppliers",
            ["AppConfig:OperationsCardDesignStoragePath"] = "data/attachments/operations/card-design",
            ["AppConfig:ContractsStoragePath"] = "data/attachments/contracts",
            ["ITEquipment:StoragePath"] = "data/attachments/it-equipment"
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", contentRoot), config);
        var health = resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true);

        Assert.True(health.IsValid, string.Join(" | ", health.Errors));
        Assert.True(health.MarkerFilePresent);
        Assert.Equal("PROD", health.MarkerEnvironment);
        Assert.Equal(Path.GetFullPath(prodRoot), resolver.GetRootPath(PersistentStorageArea.Attachments));
        Assert.Equal(Path.Combine(prodRoot, "suppliers"), resolver.GetRootPath(PersistentStorageArea.Suppliers));
        Assert.Equal(Path.Combine(prodRoot, "it-equipment"), resolver.GetRootPath(PersistentStorageArea.ITEquipment));
        Assert.Equal(Path.Combine(prodRoot, "contracts"), resolver.GetRootPath(PersistentStorageArea.Contracts));
        Assert.Equal(Path.Combine(prodRoot, "operations", "card-design"), resolver.GetRootPath(PersistentStorageArea.OperationsCardDesign));
    }

    // ─── 2. Non-Dev: Missing root fails closed (no silent creation, no fallback) ───

    [Fact]
    public void NonDev_MissingConfiguredRoot_FailsClosed_DoesNotCreateRootOrFallbackToLegacy()
    {
        var contentRoot = Path.Combine(_tempRoot, "Apps", "AlplaPortal", "Prod", "api");
        Directory.CreateDirectory(contentRoot);
        Directory.CreateDirectory(Path.Combine(_tempRoot, "Apps", "data", "attachments"));

        var missingRoot = Path.Combine(_tempRoot, "NonExistent", "Prod", "attachments");
        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = missingRoot
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", contentRoot), config);
        var health = resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true);

        Assert.False(health.IsValid);
        Assert.False(Directory.Exists(missingRoot));
        Assert.Contains(health.Errors, e => e.Contains("does not exist", StringComparison.OrdinalIgnoreCase));
        Assert.False(resolver.IsAreaHealthy(PersistentStorageArea.Attachments, out _));
    }

    // ─── 3. Non-Dev: Mandatory .storage-environment.json on Attachments AND independent subareas ───

    [Fact]
    public void NonDev_MissingEnvironmentMarker_AlwaysFailsClosedInProdAndTest()
    {
        var contentRoot = Path.Combine(_tempRoot, "api");
        Directory.CreateDirectory(contentRoot);

        var prodPath = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        Directory.CreateDirectory(prodPath); // No .storage-environment.json!

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = prodPath
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", contentRoot), config);
        var health = resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true);

        Assert.False(health.IsValid);
        Assert.Contains(health.Errors, e => e.Contains(PersistentStoragePathResolver.EnvironmentMarkerFileName, StringComparison.OrdinalIgnoreCase));
        Assert.Throws<PersistentStorageConfigurationException>(() => resolver.ResolveFilePath(PersistentStorageArea.Attachments, "doc.pdf"));
    }

    [Fact]
    public void NonDev_IndependentSubareaRoot_AlsoRequiresMatchingEnvironmentMarker()
    {
        var contentRoot = Path.Combine(_tempRoot, "api");
        Directory.CreateDirectory(contentRoot);

        var prodRoot = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        var independentContracts = Path.Combine(_tempRoot, "Data", "Prod", "contracts-separate");
        WriteMarker(prodRoot, "PROD");
        Directory.CreateDirectory(independentContracts); // Missing marker!

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = prodRoot,
            ["AppConfig:ContractsStoragePath"] = independentContracts
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", contentRoot), config);
        var healthMissing = resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true);
        Assert.False(healthMissing.IsValid);
        Assert.Contains(healthMissing.Errors, e => e.Contains("Contracts", StringComparison.OrdinalIgnoreCase));

        // Mismatched marker on independent subarea (TEST marker inside PROD instance) must also fail closed!
        WriteMarker(independentContracts, "TEST");
        var healthMismatch = resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true);
        Assert.False(healthMismatch.IsValid);
        Assert.Contains(healthMismatch.Errors, e => e.Contains("identity mismatch", StringComparison.OrdinalIgnoreCase));

        // Matching PROD marker -> succeeds!
        WriteMarker(independentContracts, "PROD");
        var healthValid = resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true);
        Assert.True(healthValid.IsValid, string.Join(" | ", healthValid.Errors));
    }

    // ─── 4. Non-Dev: Invalid, relative, drive-relative, UNC, drive root paths fail closed ───

    [Theory]
    [InlineData("Production", "")]
    [InlineData("Production", "data/attachments")]
    [InlineData("Test", "data/attachments")]
    [InlineData("Staging", "data/attachments")]
    [InlineData("Production", @"\attachments")]
    [InlineData("Production", @"D:attachments")]
    [InlineData("Production", @"\\fileserver\share\attachments")]
    [InlineData("Production", @"C:\")]
    [InlineData("Production", @"D:\AlplaPortalData\Prod\..\Test\attachments")]
    [InlineData("Production", @"D:\AlplaPortalData\bad*path")]
    public void NonDev_InvalidOrRelativeOrUncOrDriveRelativePath_FailsClosed(string envName, string configuredPath)
    {
        var contentRoot = Path.Combine(_tempRoot, "api");
        Directory.CreateDirectory(contentRoot);

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppConfig:AttachmentsStoragePath"] = configuredPath
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv(envName, contentRoot), config);
        var health = resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: false);

        Assert.False(health.IsValid);
        Assert.Throws<PersistentStorageConfigurationException>(() => resolver.GetRootPath(PersistentStorageArea.Attachments));
    }

    // ─── 5. Cross-environment protection (marker mismatch + path heuristic) ───

    [Fact]
    public void NonDev_CrossEnvironmentMarkerMismatch_AndCrossEnvironmentPath_FailClosed()
    {
        var contentRoot = Path.Combine(_tempRoot, "test-api");
        Directory.CreateDirectory(contentRoot);

        // Neutral path name (no "Prod" in path) — proves marker alone blocks cross-environment access!
        var neutralRoot = Path.Combine(_tempRoot, "Data", "VolumeA", "attachments");
        WriteMarker(neutralRoot, "PROD");

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "TEST",
            ["AppConfig:AttachmentsStoragePath"] = neutralRoot
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Test", contentRoot), config);
        var health = resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true);

        Assert.False(health.IsValid);
        Assert.Contains(health.Errors, e => e.Contains("identity mismatch", StringComparison.OrdinalIgnoreCase));
        Assert.False(resolver.IsAreaHealthy(PersistentStorageArea.Attachments, out _));

        // Defense-in-depth path heuristic
        var prodPath = Path.Combine(_tempRoot, "AlplaPortalData", "Prod", "attachments");
        WriteMarker(prodPath, "TEST");
        var pathConfig = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "TEST",
            ["AppConfig:AttachmentsStoragePath"] = prodPath
        });
        var pathResolver = new PersistentStoragePathResolver(MakeEnv("Test", contentRoot), pathConfig);
        Assert.False(pathResolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: false).IsValid);
    }

    // ─── 6. Post-startup fail-closed: root disappears OR folder swapped for junction AFTER startup ───

    [Fact]
    public void PostStartup_RootDisappearsAfterStartup_FailsClosedWithoutRecreatingRoot()
    {
        var contentRoot = Path.Combine(_tempRoot, "api");
        Directory.CreateDirectory(contentRoot);
        var prodRoot = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        WriteMarker(prodRoot, "PROD");

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = prodRoot
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", contentRoot), config);
        Assert.True(resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true).IsValid);

        // Simulate drive unmount / root deletion AFTER startup succeeded
        Directory.Delete(prodRoot, recursive: true);
        Assert.False(Directory.Exists(prodRoot));

        Assert.Throws<PersistentStorageConfigurationException>(() =>
            resolver.ResolveFilePath(PersistentStorageArea.Attachments, "doc.pdf"));
        Assert.Throws<PersistentStorageConfigurationException>(() =>
            resolver.ResolveSubdirectoryPath(PersistentStorageArea.Suppliers, "213"));
        Assert.False(Directory.Exists(prodRoot)); // Must NOT have recreated it!
        Assert.False(resolver.IsAreaHealthy(PersistentStorageArea.Attachments, out _));
    }

    [Fact]
    public void PostStartup_SubfolderReplacedWithJunctionAfterStartup_IsBlockedImmediately()
    {
        var contentRoot = Path.Combine(_tempRoot, "api");
        Directory.CreateDirectory(contentRoot);
        var prodRoot = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        var externalSecret = Path.Combine(_tempRoot, "ExternalSecret");
        WriteMarker(prodRoot, "PROD");
        Directory.CreateDirectory(externalSecret);
        File.WriteAllText(Path.Combine(externalSecret, "secret.pdf"), "secret");

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = prodRoot
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", contentRoot), config);
        Assert.True(resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true).IsValid);

        // Replace normal suppliers directory with a directory junction AFTER startup!
        var suppliersDir = Path.Combine(prodRoot, "suppliers");
        Directory.Delete(suppliersDir, recursive: true);
        CreateDirectoryJunction(suppliersDir, externalSecret);

        Assert.Throws<PersistentStorageSecurityException>(() =>
            resolver.ResolveFilePath(PersistentStorageArea.Suppliers, "suppliers/secret.pdf"));
        Assert.False(resolver.IsAreaHealthy(PersistentStorageArea.Suppliers, out _));
    }

    // ─── 7. Precedence & Area Overlap Validation ───

    [Fact]
    public void NonDev_ExplicitAbsoluteSubareaOverridesDerivedDefault_AndOverlappingSubareasAreRejected()
    {
        var contentRoot = Path.Combine(_tempRoot, "api");
        Directory.CreateDirectory(contentRoot);
        var rootPath = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        var customContracts = Path.Combine(_tempRoot, "Data", "Prod", "contracts-dedicated");
        WriteMarker(rootPath, "PROD");
        WriteMarker(customContracts, "PROD");

        var validConfig = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = rootPath,
            ["AppConfig:ContractsStoragePath"] = customContracts,
            ["AppConfig:SuppliersStoragePath"] = "data/attachments/suppliers"
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", contentRoot), validConfig);
        Assert.True(resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true).IsValid);
        Assert.Equal(Path.GetFullPath(customContracts), resolver.GetRootPath(PersistentStorageArea.Contracts));
        Assert.Equal(Path.Combine(rootPath, "suppliers"), resolver.GetRootPath(PersistentStorageArea.Suppliers));

        var overlapConfig = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = rootPath,
            ["AppConfig:SuppliersStoragePath"] = customContracts,
            ["AppConfig:ContractsStoragePath"] = customContracts
        });
        var overlapResolver = new PersistentStoragePathResolver(MakeEnv("Production", contentRoot), overlapConfig);
        var health = overlapResolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: false);
        Assert.False(health.IsValid);
        Assert.Contains(health.Errors, e => e.Contains("overlap", StringComparison.OrdinalIgnoreCase));
    }

    // ─── 8. CORE REGRESSION: Exact reproduction of 10/12/2026 incident ───

    [Fact]
    public async Task IncidentReproduction_CreatingAlternativeOperationsDirectoryAtRuntime_DoesNotAlterAttachmentsPath()
    {
        var iisApiRoot = Path.Combine(_tempRoot, "Apps", "AlplaPortal", "Prod", "api");
        var legacyAttachments = Path.Combine(_tempRoot, "Apps", "data", "attachments");
        var configuredRoot = Path.Combine(_tempRoot, "AlplaPortalData", "Prod", "attachments");

        Directory.CreateDirectory(iisApiRoot);
        Directory.CreateDirectory(legacyAttachments);
        WriteMarker(configuredRoot, "PROD");

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = configuredRoot,
            ["AppConfig:SuppliersStoragePath"] = "data/attachments/suppliers",
            ["AppConfig:OperationsCardDesignStoragePath"] = "data/attachments/operations/card-design",
            ["AppConfig:ContractsStoragePath"] = "data/attachments/contracts",
            ["ITEquipment:StoragePath"] = "data/attachments/it-equipment"
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", iisApiRoot), config);
        Assert.True(resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true).IsValid);

        var oldRef = $"{Guid.NewGuid()}.pdf";
        var oldFilePath = resolver.ResolveFilePath(PersistentStorageArea.Attachments, oldRef);
        await File.WriteAllTextAsync(oldFilePath, "old-document-content");

        // Simulate exact 10/12/2026 event: creating ContentRoot\data\attachments\operations\card-design
        Directory.CreateDirectory(Path.Combine(iisApiRoot, "data", "attachments", "operations", "card-design"));

        var resolverAfterIncident = new PersistentStoragePathResolver(MakeEnv("Production", iisApiRoot), config);
        Assert.Equal(configuredRoot, resolverAfterIncident.GetRootPath(PersistentStorageArea.Attachments));
        Assert.Equal(Path.Combine(configuredRoot, "operations", "card-design"), resolverAfterIncident.GetRootPath(PersistentStorageArea.OperationsCardDesign));

        var resolvedOldAfter = resolverAfterIncident.ResolveFilePath(PersistentStorageArea.Attachments, oldRef);
        Assert.Equal(oldFilePath, resolvedOldAfter);
        Assert.Equal("old-document-content", await File.ReadAllTextAsync(resolvedOldAfter));

        var newRef = $"{Guid.NewGuid()}.pdf";
        var resolvedNew = resolverAfterIncident.ResolveFilePath(PersistentStorageArea.Attachments, newRef);
        Assert.StartsWith(configuredRoot + Path.DirectorySeparatorChar, resolvedNew, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(iisApiRoot, resolvedNew, StringComparison.OrdinalIgnoreCase);
    }

    // ─── 9. Security: Path Traversal, Rooted, UNC, Sibling Prefix, Empty, Cross-Area, Junction ───

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../secret.txt")]
    [InlineData(@"..\secret.txt")]
    [InlineData(@"sub\..\..\secret.txt")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData(@"\\server\share\secret.pdf")]
    [InlineData(@"C:relative-drive.pdf")]
    [InlineData(@"\root-relative.pdf")]
    [InlineData("bad*name.pdf")]
    public void Security_MaliciousOrInvalidReferences_AreBlocked(string badRef)
    {
        var root = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        WriteMarker(root, "PROD");
        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = root
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", _tempRoot), config);
        Assert.Throws<PersistentStorageSecurityException>(() => resolver.ResolveFilePath(PersistentStorageArea.Attachments, badRef));
    }

    [Fact]
    public void Security_SiblingPrefixDirectoryEscape_IsBlocked()
    {
        var root = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        var sibling = Path.Combine(_tempRoot, "Data", "Prod", "attachments-evil");
        WriteMarker(root, "PROD");
        Directory.CreateDirectory(sibling);
        File.WriteAllText(Path.Combine(sibling, "secret.pdf"), "secret");

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = root
        });
        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", _tempRoot), config);

        Assert.Throws<PersistentStorageSecurityException>(() =>
            resolver.ResolveFilePath(PersistentStorageArea.Attachments, @"..\attachments-evil\secret.pdf"));
    }

    [Theory]
    [InlineData("suppliers/213/doc.pdf")]
    [InlineData(@"suppliers\213\doc.pdf")]
    [InlineData("contracts/11111111-1111-1111-1111-111111111111/doc.pdf")]
    [InlineData("it-equipment/doc.pdf")]
    [InlineData("operations/card-design/img.png")]
    public void Security_AttachmentsAreaCannotAccessSubareaDocuments(string crossAreaRef)
    {
        var root = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        WriteMarker(root, "PROD");
        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = root
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", _tempRoot), config);
        Assert.Throws<PersistentStorageSecurityException>(() =>
            resolver.ResolveFilePath(PersistentStorageArea.Attachments, crossAreaRef));
    }

    [Fact]
    public void Security_DirectoryJunctionInsideStorageArea_IsBlocked()
    {
        var root = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        var externalSecretDir = Path.Combine(_tempRoot, "ExternalSecret");
        WriteMarker(root, "PROD");
        Directory.CreateDirectory(externalSecretDir);
        File.WriteAllText(Path.Combine(externalSecretDir, "secret.pdf"), "top-secret");

        var junctionPath = Path.Combine(root, "escape-link");
        CreateDirectoryJunction(junctionPath, externalSecretDir);

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = root
        });
        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", _tempRoot), config);

        Assert.Throws<PersistentStorageSecurityException>(() =>
            resolver.ResolveFilePath(PersistentStorageArea.Attachments, @"escape-link\secret.pdf"));
    }

    // ─── 10. Secondary AttachmentsController constructor does NOT bypass protections ───

    [Fact]
    public void Security_AttachmentsControllerLegacyConstructor_EnforcesResolverProtections()
    {
        // When EnvironmentName is explicitly Production with a relative path, legacy ctor still fails closed!
        var prodEnv = MakeEnv("Production", _tempRoot);
        var badConfig = MakeConfig(new Dictionary<string, string?> { ["AppConfig:AttachmentsStoragePath"] = "data/attachments" });
        var secOpts = Options.Create(new SecurityOptions());

        using var db = MakeInMemoryDb();
        Assert.Throws<PersistentStorageConfigurationException>(() =>
            new AttachmentsController(db, prodEnv, secOpts, badConfig));

        // Even with mocked Dev env, resolver inside legacy ctor still blocks traversal & cross-area refs
        var devEnv = MakeEnv("Development", _tempRoot);
        var devConfig = MakeConfig(new Dictionary<string, string?> { ["AppConfig:AttachmentsStoragePath"] = Path.Combine(_tempRoot, "dev-att") });
        var legacyResolver = PersistentStoragePathResolver.CreateForLegacyUnitTests(devEnv, devConfig);
        Assert.Throws<PersistentStorageSecurityException>(() => legacyResolver.ResolveFilePath(PersistentStorageArea.Attachments, "../escape.pdf"));
        Assert.Throws<PersistentStorageSecurityException>(() => legacyResolver.ResolveFilePath(PersistentStorageArea.Attachments, "suppliers/213/doc.pdf"));
    }

    // ─── 11. DI Container Verification (same Singleton shared across all consumers) ───

    [Fact]
    public void DiRegistration_MatchesProgramCs_AndSharesSingleResolverInstance()
    {
        var prodRoot = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        WriteMarker(prodRoot, "PROD");

        var services = new ServiceCollection();
        services.AddSingleton(MakeEnv("Production", _tempRoot));
        services.AddSingleton(MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = prodRoot
        }));
        services.AddLogging();
        services.AddSingleton<IPersistentStoragePathResolver, PersistentStoragePathResolver>();

        using var sp = services.BuildServiceProvider();
        var r1 = sp.GetRequiredService<IPersistentStoragePathResolver>();
        var r2 = sp.GetRequiredService<IPersistentStoragePathResolver>();

        Assert.Same(r1, r2);
        Assert.True(r1.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true).IsValid);
    }

    // ─── 12. Legacy SQL Reference Compatibility (All 5 Modules) ───

    [Fact]
    public void LegacySqlReferences_AllFiveModules_ResolveCorrectlyWithoutSqlChanges()
    {
        var root = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        WriteMarker(root, "PROD");
        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = root
        });
        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", _tempRoot), config);

        var reqPath = resolver.ResolveFilePath(PersistentStorageArea.Attachments, "a1b2c3d4-0000-0000-0000-000000000001.pdf");
        Assert.Equal(Path.Combine(root, "a1b2c3d4-0000-0000-0000-000000000001.pdf"), reqPath);

        var supPath = resolver.ResolveFilePath(PersistentStorageArea.Suppliers, "suppliers/213/file-1.pdf");
        Assert.Equal(Path.Combine(root, "suppliers", "213", "file-1.pdf"), supPath);

        var itPath = resolver.ResolveFilePath(PersistentStorageArea.ITEquipment, "term_2026_001.pdf");
        Assert.Equal(Path.Combine(root, "it-equipment", "term_2026_001.pdf"), itPath);

        var contractLegacyBackslash = resolver.ResolveFilePath(PersistentStorageArea.Contracts, @"data\attachments\contracts\11111111-1111-1111-1111-111111111111\doc.pdf");
        var contractLegacySlash = resolver.ResolveFilePath(PersistentStorageArea.Contracts, "data/attachments/contracts/11111111-1111-1111-1111-111111111111/doc.pdf");
        var expectedContract = Path.Combine(root, "contracts", "11111111-1111-1111-1111-111111111111", "doc.pdf");
        Assert.Equal(expectedContract, contractLegacyBackslash);
        Assert.Equal(expectedContract, contractLegacySlash);

        var opsPath = resolver.ResolveFilePath(PersistentStorageArea.OperationsCardDesign, "22222222-2222-2222-2222-222222222222.png");
        Assert.Equal(Path.Combine(root, "operations", "card-design", "22222222-2222-2222-2222-222222222222.png"), opsPath);
    }

    // ─── 13. Suppliers Regression: Supplier 213 (4 Documents Upload & Download Consistency) ───

    [Fact]
    public async Task Suppliers_Supplier213Regression_FourDocumentsUploadedAndDownloadedFromSameArea()
    {
        var iisApiRoot = Path.Combine(_tempRoot, "Apps", "AlplaPortal", "Prod", "api");
        var legacySuppliers = Path.Combine(_tempRoot, "Apps", "data", "attachments", "suppliers");
        var configuredRoot = Path.Combine(_tempRoot, "AlplaPortalData", "Prod", "attachments");
        var dedicatedSuppliers = Path.Combine(_tempRoot, "AlplaPortalData", "Prod", "suppliers-custom");

        Directory.CreateDirectory(Path.Combine(iisApiRoot, "data", "attachments"));
        Directory.CreateDirectory(legacySuppliers);
        WriteMarker(configuredRoot, "PROD");
        WriteMarker(dedicatedSuppliers, "PROD");

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = configuredRoot,
            ["AppConfig:SuppliersStoragePath"] = dedicatedSuppliers
        });
        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", iisApiRoot), config);

        using var db = MakeInMemoryDb();
        var userId = Guid.NewGuid();
        db.Suppliers.Add(new Supplier { Id = 213, Name = "Fornecedor 213 Lda", IsActive = true });
        await db.SaveChangesAsync();

        var capEval = new Mock<ISupplierCapabilityEvaluator>();
        capEval.Setup(x => x.EvaluateAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SupplierSheetCapabilities { CanView = true, CanUploadDocuments = true, CanDeleteDocuments = true });

        var services = new ServiceCollection();
        services.AddSingleton<IPersistentStoragePathResolver>(resolver);
        var sp = services.BuildServiceProvider();

        var controller = new LookupsController(
            db,
            NullLogger<LookupsController>.Instance,
            null!,
            new Mock<ISupplierCreationService>().Object,
            new Mock<IInternalCompanyGuard>().Object,
            capEval.Object);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = sp,
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                    new Claim(ClaimTypes.Role, RoleConstants.SystemAdministrator)
                }, "Test"))
            }
        };

        var docTypes = new[] { "CONTRIBUINTE", "CERTIDAO_COMERCIAL", "DIARIO_REPUBLICA", "ALVARA" };
        foreach (var docType in docTypes)
        {
            var formFile = MakeFormFile($"{docType.ToLowerInvariant()}_213.pdf", $"content-{docType}-213");
            var uploadResult = await controller.UploadSupplierDocument(213, formFile, docType);
            var ok = Assert.IsType<OkObjectResult>(uploadResult);
            Assert.NotNull(ok.Value);
        }

        var persistedDocs = await db.SupplierDocuments.Where(d => d.SupplierId == 213 && !d.IsDeleted).ToListAsync();
        Assert.Equal(4, persistedDocs.Count);

        foreach (var doc in persistedDocs)
        {
            Assert.StartsWith("suppliers/213/", doc.StoragePath);
            var expectedPhysical = resolver.ResolveFilePath(PersistentStorageArea.Suppliers, doc.StoragePath);
            Assert.StartsWith(dedicatedSuppliers, expectedPhysical, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(expectedPhysical));

            var dlResult = await controller.DownloadSupplierDocument(doc.Id);
            var fileResult = Assert.IsType<FileContentResult>(dlResult);
            Assert.True(fileResult.FileContents.Length > 0);
        }
    }

    // ─── 14. Contracts & OCR: Zero CWD dependency + Legacy SQL format preserved ───

    [Fact]
    public async Task Contracts_UploadDownloadAndOcr_IndependentOfCwd_PreservesLegacySqlStoragePath()
    {
        var configuredRoot = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        var contractsDir = Path.Combine(configuredRoot, "contracts");
        var unrelatedCwd = Path.Combine(_tempRoot, "UnrelatedCwd");
        WriteMarker(configuredRoot, "PROD");
        Directory.CreateDirectory(contractsDir);
        Directory.CreateDirectory(unrelatedCwd);

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = configuredRoot,
            ["AppConfig:ContractsStoragePath"] = "data/attachments/contracts"
        });
        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", _tempRoot), config);

        using var db = MakeInMemoryDb();
        var userId = Guid.NewGuid();
        var contractId = Guid.NewGuid();
        db.Users.Add(new User { Id = userId, FullName = "Contract Tester", Email = "ct@alpla.local", PasswordHash = "x", IsActive = true });
        db.Contracts.Add(new Contract { Id = contractId, ContractNumber = "CTR-2026-0001", Title = "Contrato Teste", StatusCode = "DRAFT" });
        await db.SaveChangesAsync();

        var controller = new ContractsController(
            db,
            NullLogger<ContractsController>.Instance,
            new Mock<IServiceScopeFactory>().Object,
            new Mock<IApprovalRoutingService>().Object,
            resolver);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                    new Claim(ClaimTypes.Role, RoleConstants.SystemAdministrator)
                }, "Test"))
            }
        };

        var originalCwd = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(unrelatedCwd);

            var file = MakeFormFile("contrato_original.pdf", "pdf-bytes-contract-test");
            var uploadRes = await controller.UploadDocument(contractId, file, "ORIGINAL", "Teste CWD");
            Assert.IsType<OkObjectResult>(uploadRes.Result);

            var doc = await db.ContractDocuments.SingleAsync(d => d.ContractId == contractId);
            Assert.StartsWith(Path.Combine("data", "attachments", "contracts", contractId.ToString()), doc.StoragePath);
            Assert.False(Directory.Exists(Path.Combine(unrelatedCwd, "data")));
            var resolved = resolver.ResolveFilePath(PersistentStorageArea.Contracts, doc.StoragePath);
            Assert.True(File.Exists(resolved));

            var dlRes = await controller.DownloadDocument(contractId, doc.Id);
            var fsResult = Assert.IsType<FileStreamResult>(dlRes);
            await fsResult.FileStream.DisposeAsync();

            var extractionMock = new Mock<IDocumentExtractionService>();
            extractionMock.Setup(e => e.ExtractAsync(It.IsAny<Stream>(), It.IsAny<string>(), "CONTRACT", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ExtractionResultDto { Success = false });

            var processor = new ContractOcrBackgroundProcessor(
                db,
                extractionMock.Object,
                new Mock<IContractOcrNormalisationService>().Object,
                resolver,
                NullLogger<ContractOcrBackgroundProcessor>.Instance);

            await processor.ProcessAsync(contractId, doc.Id, userId);

            extractionMock.Verify(
                e => e.ExtractAsync(It.IsAny<Stream>(), "contrato_original.pdf", "CONTRACT", It.IsAny<CancellationToken>()),
                Times.Once);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
        }
    }

    // ─── 15. IT Equipment + Static Templates/Branding Preservation ───

    [Fact]
    public async Task ITEquipment_UploadAndDownloadUseITEquipmentArea_AndPathResolutionHelperPreservesStaticTemplates()
    {
        var configuredRoot = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        var itStorage = Path.Combine(configuredRoot, "it-equipment");
        var contentRoot = Path.Combine(_tempRoot, "api");
        var templatesDir = Path.Combine(contentRoot, "data", "templates", "it-equipment");
        var brandingDir = Path.Combine(contentRoot, "data", "templates", "branding");

        WriteMarker(configuredRoot, "PROD");
        Directory.CreateDirectory(itStorage);
        Directory.CreateDirectory(templatesDir);
        Directory.CreateDirectory(brandingDir);

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = configuredRoot,
            ["ITEquipment:StoragePath"] = "data/attachments/it-equipment",
            ["ITEquipment:TemplatesPath"] = "data/templates/it-equipment",
            ["ITEquipment:BrandingPath"] = "data/templates/branding"
        });
        var env = MakeEnv("Production", contentRoot);
        var resolver = new PersistentStoragePathResolver(env, config);

        var tplRes = PathResolutionHelper.ResolvePath(env, config, "ITEquipment:TemplatesPath", Path.Combine("data", "templates", "it-equipment"));
        var brandRes = PathResolutionHelper.ResolvePath(env, config, "ITEquipment:BrandingPath", Path.Combine("data", "templates", "branding"));
        Assert.True(tplRes.Exists);
        Assert.Equal(Path.GetFullPath(templatesDir), tplRes.ResolvedPath);
        Assert.True(brandRes.Exists);
        Assert.Equal(Path.GetFullPath(brandingDir), brandRes.ResolvedPath);

        using var db = MakeInMemoryDb();
        var eqId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        db.ITEquipments.Add(new ITEquipment { Id = eqId, AssetTag = "IT-0001", EquipmentType = "LAPTOP", StatusCode = "AVAILABLE", IsActive = true });
        await db.SaveChangesAsync();

        var controller = new ITEquipmentDocumentsController(db, resolver);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                    new Claim(ClaimTypes.Role, RoleConstants.IT)
                }, "Test"))
            }
        };

        var upload = await controller.Upload(eqId, MakeFormFile("fatura.pdf", "it-pdf-content"), ITEquipmentConstants.DocumentType.PurchaseDocument, null, null, null);
        Assert.IsType<OkObjectResult>(upload);

        var doc = await db.ITEquipmentDocuments.SingleAsync(d => d.EquipmentId == eqId);
        Assert.True(File.Exists(Path.Combine(itStorage, doc.StorageReference)));

        var dl = await controller.Download(eqId, doc.Id);
        var fileRes = Assert.IsType<FileContentResult>(dl);
        Assert.Equal("it-pdf-content", Encoding.UTF8.GetString(fileRes.FileContents));
    }

    // ─── 16. Overwrite Protection ───

    [Fact]
    public void OverwriteProtection_FileModeCreateNew_RefusesToOverwriteExistingFile()
    {
        var root = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        WriteMarker(root, "PROD");
        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = root
        });
        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", _tempRoot), config);

        var filePath = resolver.ResolveFilePath(PersistentStorageArea.Attachments, "existing-doc.pdf");
        File.WriteAllText(filePath, "original-bytes");

        Assert.Throws<IOException>(() =>
        {
            using var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        });
        Assert.Equal("original-bytes", File.ReadAllText(filePath));
    }

    // ─── 17. Operations Viana3DesignAssetService.ReconcileAsync Special Protections ───

    [Fact]
    public async Task Operations_Viana3ReconcileAsync_DefaultDisabled_AuditOnly_AndCrossModuleProtection()
    {
        var root = Path.Combine(_tempRoot, "Data", "Prod", "attachments");
        var opsDir = Path.Combine(root, "operations", "card-design");
        var suppliersDir = Path.Combine(root, "suppliers");
        WriteMarker(root, "PROD");
        Directory.CreateDirectory(opsDir);
        Directory.CreateDirectory(suppliersDir);

        var orphanFileName = $"{Guid.NewGuid():D}.png";
        var orphanFilePath = Path.Combine(opsDir, orphanFileName);
        await File.WriteAllBytesAsync(orphanFilePath, new byte[] { 1, 2, 3 });
        File.SetLastWriteTimeUtc(orphanFilePath, DateTime.UtcNow.AddHours(-3));

        var requestAttachmentPath = Path.Combine(root, $"{Guid.NewGuid():D}.png");
        await File.WriteAllBytesAsync(requestAttachmentPath, new byte[] { 4, 5, 6 });
        File.SetLastWriteTimeUtc(requestAttachmentPath, DateTime.UtcNow.AddHours(-3));

        var supplierDocPath = Path.Combine(suppliersDir, $"{Guid.NewGuid():D}.png");
        await File.WriteAllBytesAsync(supplierDocPath, new byte[] { 7, 8, 9 });
        File.SetLastWriteTimeUtc(supplierDocPath, DateTime.UtcNow.AddHours(-3));

        using var db = MakeInMemoryDb();
        var scopeMock = new Mock<IServiceScope>();
        var spMock = new Mock<IServiceProvider>();
        spMock.Setup(s => s.GetService(typeof(ApplicationDbContext))).Returns(db);
        scopeMock.Setup(s => s.ServiceProvider).Returns(spMock.Object);
        var scopeFactoryMock = new Mock<IServiceScopeFactory>();
        scopeFactoryMock.Setup(f => f.CreateScope()).Returns(scopeMock.Object);
        var adminLog = new AdminLogWriter(scopeFactoryMock.Object, new HttpContextAccessor(), NullLogger<AdminLogWriter>.Instance);

        // Case A: Config key omitted -> fail-safe default DISABLES deletions!
        var configOmitted = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = root
        });
        var resolver = new PersistentStoragePathResolver(MakeEnv("Production", _tempRoot), configOmitted);
        var svcDefault = new Viana3DesignAssetService(db, adminLog, resolver, configOmitted, NullLogger<Viana3DesignAssetService>.Instance);
        var defaultResult = await svcDefault.ReconcileAsync(auditOnly: false);
        Assert.True(defaultResult.DeletionsDisabled);
        Assert.True(defaultResult.AuditOnly);
        Assert.Equal(1, defaultResult.OrphanFilesDetected);
        Assert.Equal(0, defaultResult.OrphanFilesRemoved);
        Assert.True(File.Exists(orphanFilePath));

        // Case B: Explicitly enabled (false) + auditOnly=true -> still deletes ZERO files
        var configEnabled = MakeConfig(new Dictionary<string, string?>
        {
            ["AppEnvironment:Code"] = "PROD",
            ["AppConfig:AttachmentsStoragePath"] = root,
            [Viana3DesignAssetService.DisableDeletionsConfigKey] = "false"
        });
        var svcEnabled = new Viana3DesignAssetService(db, adminLog, resolver, configEnabled, NullLogger<Viana3DesignAssetService>.Instance);
        var auditResult = await svcEnabled.ReconcileAsync(auditOnly: true);
        Assert.True(auditResult.AuditOnly);
        Assert.Equal(1, auditResult.OrphanFilesDetected);
        Assert.Equal(0, auditResult.OrphanFilesRemoved);
        Assert.True(File.Exists(orphanFilePath));

        // Case C: Explicitly authorized deletion -> deletes ONLY orphan in OperationsCardDesign; other modules untouched!
        var liveResult = await svcEnabled.ReconcileAsync(auditOnly: false);
        Assert.False(liveResult.AuditOnly);
        Assert.Equal(1, liveResult.OrphanFilesRemoved);
        Assert.False(File.Exists(orphanFilePath));
        Assert.True(File.Exists(requestAttachmentPath));
        Assert.True(File.Exists(supplierDocPath));

        // Case D: Unhealthy storage (directory disappeared) -> aborts with error
        Directory.Delete(opsDir, recursive: true);
        var unhealthyResult = await svcEnabled.ReconcileAsync(auditOnly: false);
        Assert.NotEmpty(unhealthyResult.Errors);
        Assert.Equal(0, unhealthyResult.OrphanFilesRemoved);
    }

    // ─── 18. Development Environment: Deterministic Resolution + Controlled Directory Creation ───

    [Fact]
    public void Development_RelativeConfig_ResolvesDeterministicallyFromRepoRoot_AndCreatesLocalDirs()
    {
        var fakeRepoRoot = Path.Combine(_tempRoot, "repo");
        var fakeApiContentRoot = Path.Combine(fakeRepoRoot, "src", "backend", "AlplaPortal.Api");
        Directory.CreateDirectory(fakeApiContentRoot);

        var config = MakeConfig(new Dictionary<string, string?>
        {
            ["AppConfig:AttachmentsStoragePath"] = "data/attachments",
            ["AppConfig:SuppliersStoragePath"] = "data/attachments/suppliers",
            ["AppConfig:ContractsStoragePath"] = "data/attachments/contracts",
            ["AppConfig:OperationsCardDesignStoragePath"] = "data/attachments/operations/card-design",
            ["ITEquipment:StoragePath"] = "data/attachments/it-equipment"
        });

        var resolver = new PersistentStoragePathResolver(MakeEnv("Development", fakeApiContentRoot), config);
        var health = resolver.ValidateAllAreas(ensureDirectoriesAndProbeWrite: true);

        Assert.True(health.IsValid, string.Join(" | ", health.Errors));
        Assert.Equal(Path.Combine(fakeRepoRoot, "data", "attachments"), resolver.GetRootPath(PersistentStorageArea.Attachments));
        Assert.True(Directory.Exists(Path.Combine(fakeRepoRoot, "data", "attachments", "suppliers")));
        Assert.True(Directory.Exists(Path.Combine(fakeRepoRoot, "data", "attachments", "contracts")));
        Assert.True(Directory.Exists(Path.Combine(fakeRepoRoot, "data", "attachments", "it-equipment")));
        Assert.True(Directory.Exists(Path.Combine(fakeRepoRoot, "data", "attachments", "operations", "card-design")));
    }
}
