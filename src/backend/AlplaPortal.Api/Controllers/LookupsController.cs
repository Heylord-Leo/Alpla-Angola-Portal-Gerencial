using AlplaPortal.Application.DTOs.Requests;
using AlplaPortal.Application.Interfaces;
using AlplaPortal.Domain.Constants;
using AlplaPortal.Domain.Services;
using AlplaPortal.Infrastructure.Data;
using AlplaPortal.Infrastructure.Services.Approvals;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace AlplaPortal.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class LookupsController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly ILogger<LookupsController> _logger;
    private readonly DepartmentManagerService _departmentManagers;
    private readonly ISupplierCreationService _supplierCreation;
    private readonly IInternalCompanyGuard _internalCompanies;
    private readonly ISupplierCapabilityEvaluator _supplierCapabilities;

    public LookupsController(ApplicationDbContext context, ILogger<LookupsController> logger, DepartmentManagerService departmentManagers, ISupplierCreationService supplierCreation, IInternalCompanyGuard internalCompanies, ISupplierCapabilityEvaluator supplierCapabilities)
    {
        _context = context;
        _logger = logger;
        _departmentManagers = departmentManagers;
        _supplierCreation = supplierCreation;
        _internalCompanies = internalCompanies;
        _supplierCapabilities = supplierCapabilities;
    }

    // ─── Phase 3D: Supplier Sheet authorization helpers ───
    private Guid CurrentUserGuid =>
        Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var g) ? g : Guid.Empty;

    private IReadOnlyCollection<string> CurrentUserRoleNames =>
        User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray();

    /// <summary>Resolve the caller's Supplier Sheet capabilities for one supplier (server-side authority).</summary>
    private Task<SupplierSheetCapabilities> ResolveSupplierCapabilitiesAsync(int supplierId) =>
        _supplierCapabilities.EvaluateAsync(supplierId, CurrentUserGuid, CurrentUserRoleNames);

    /// <summary>
    /// Read gate for the SECONDARY supplier reads (completeness / history) that are shared with the
    /// approval center: allowed for anyone who may view the ficha (request-scoped for Buyer) OR for an
    /// Area/Final Approver, who legitimately reads these while approving but has no ficha-edit surface.
    /// </summary>
    private async Task<bool> CanReadSupplierSecondaryAsync(int supplierId)
    {
        var roles = CurrentUserRoleNames;
        if (roles.Contains(RoleConstants.AreaApprover) || roles.Contains(RoleConstants.FinalApprover)) return true;
        var caps = await ResolveSupplierCapabilitiesAsync(supplierId);
        return caps.CanView;
    }


    [HttpGet("units")]
    public async Task<IActionResult> GetUnits([FromQuery] bool includeInactive = false)
    {
        var unitsQuery = _context.Units.AsQueryable();
        
        if (!includeInactive)
        {
            unitsQuery = unitsQuery.Where(u => u.IsActive);
        }

        var units = await unitsQuery
            .OrderBy(u => u.Name)
            .Select(u => new { u.Id, u.Code, u.Name, u.IsActive, u.AllowsDecimalQuantity })
            .ToListAsync();

        return Ok(units);
    }

    [HttpPost("units")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> CreateUnit([FromBody] CreateUnitDto dto)
    {
        var entity = new Domain.Entities.Unit { Code = dto.Code?.ToUpper() ?? string.Empty, Name = dto.Name, IsActive = true, AllowsDecimalQuantity = dto.AllowsDecimalQuantity };
        _context.Units.Add(entity);
        
        try
        {
            await _context.SaveChangesAsync();
            return Created($"/api/v1/lookups/units/{entity.Id}", new { entity.Id, entity.Code, entity.Name, entity.IsActive, entity.AllowsDecimalQuantity });
        }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("IX_Units_Code") == true)
        {
            return Conflict(new ProblemDetails 
            { 
                Title = "Regra de Negócio Violada", 
                Detail = $"A Unidade com o código '{dto.Code}' já existe. Não são permitidas duplicidades.", 
                Status = 409 
            });
        }
    }

    [HttpPut("units/{id}")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> UpdateUnit(int id, [FromBody] CreateUnitDto dto)
    {
        var entity = await _context.Units.FindAsync(id);
        if (entity == null) return NotFound();

        // Historical Immutability Check
        if (await _context.RequestLineItems.AnyAsync(r => r.UnitId == id))
        {
            return Conflict(new ProblemDetails
            {
                Title = "Regra de Negócio Violada",
                Detail = "Este registro já está em uso por pedidos históricos e não pode ser alterado. Por favor, desative-o e crie um novo para preservar o histórico.",
                Status = 409
            });
        }

        entity.Code = dto.Code?.ToUpper() ?? string.Empty;
        entity.Name = dto.Name;
        entity.AllowsDecimalQuantity = dto.AllowsDecimalQuantity;
        
        try
        {
            await _context.SaveChangesAsync();
            return NoContent();
        }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("IX_Units_Code") == true)
        {
            return Conflict(new ProblemDetails 
            { 
                Title = "Regra de Negócio Violada", 
                Detail = $"A Unidade com o código '{dto.Code}' já existe. Não são permitidas duplicidades.", 
                Status = 409 
            });
        }
    }

    [HttpPut("units/{id}/toggle-active")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> ToggleUnitActive(int id)
    {
        var entity = await _context.Units.FindAsync(id);
        if (entity == null) return NotFound();
        
        entity.IsActive = !entity.IsActive;
        await _context.SaveChangesAsync();
        return NoContent();
    }

    [HttpGet("currencies")]
    public async Task<IActionResult> GetCurrencies([FromQuery] bool includeInactive = false)
    {
        var currencyQuery = _context.Currencies.AsQueryable();

        if (!includeInactive)
        {
            currencyQuery = currencyQuery.Where(c => c.IsActive);
        }

        var currencies = await currencyQuery
            .OrderBy(c => c.Code)
            .Select(c => new { c.Id, c.Code, c.Symbol, c.IsActive })
            .ToListAsync();

        return Ok(currencies);
    }

    [HttpGet("request-types")]
    public async Task<IActionResult> GetRequestTypes([FromQuery] bool includeInactive = false)
    {
        var query = _context.RequestTypes.AsQueryable();
        if (!includeInactive) query = query.Where(rt => rt.IsActive);

        var items = await query
            .OrderBy(rt => rt.Name)
            .Select(rt => new { rt.Id, rt.Code, rt.Name, rt.IsActive })
            .ToListAsync();

        return Ok(items);
    }

    [HttpPost("currencies")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> CreateCurrency([FromBody] CreateCurrencyDto dto)
    {
        var entity = new Domain.Entities.Currency { Code = dto.Code.ToUpper(), Symbol = dto.Symbol, IsActive = true };
        _context.Currencies.Add(entity);
        
        try
        {
            await _context.SaveChangesAsync();
            return Created($"/api/v1/lookups/currencies/{entity.Id}", new { entity.Id, entity.Code, entity.Symbol, entity.IsActive });
        }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("IX_Currencies_Code") == true)
        {
            return Conflict(new ProblemDetails 
            { 
                Title = "Regra de Negócio Violada", 
                Detail = $"A Moeda com o código '{dto.Code}' já existe.", 
                Status = 409 
            });
        }
    }

    [HttpPut("currencies/{id}")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> UpdateCurrency(int id, [FromBody] CreateCurrencyDto dto)
    {
        var entity = await _context.Currencies.FindAsync(id);
        if (entity == null) return NotFound();

        // Historical Immutability Check
        if (await _context.Requests.AnyAsync(r => r.CurrencyId == id) || await _context.RequestLineItems.AnyAsync(r => r.CurrencyId == id))
        {
            return Conflict(new ProblemDetails
            {
                Title = "Regra de Negócio Violada",
                Detail = "Este registro já está em uso por pedidos históricos e não pode ser alterado. Por favor, desative-o e crie um novo para preservar o histórico.",
                Status = 409
            });
        }

        entity.Code = dto.Code.ToUpper();
        entity.Symbol = dto.Symbol;

        try
        {
            await _context.SaveChangesAsync();
            return NoContent();
        }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("IX_Currencies_Code") == true)
        {
            return Conflict(new ProblemDetails 
            { 
                Title = "Regra de Negócio Violada", 
                Detail = $"A Moeda com o código '{dto.Code}' já existe.", 
                Status = 409 
            });
        }
    }

    [HttpPut("currencies/{id}/toggle-active")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> ToggleCurrencyActive(int id)
    {
        var entity = await _context.Currencies.FindAsync(id);
        if (entity == null) return NotFound();
        
        entity.IsActive = !entity.IsActive;
        await _context.SaveChangesAsync();
        return NoContent();
    }

    [HttpGet("request-statuses")]
    public async Task<IActionResult> GetRequestStatuses([FromQuery] bool includeInactive = false)
    {
        var query = _context.RequestStatuses.AsQueryable();

        if (!includeInactive)
        {
            query = query.Where(c => c.IsActive);
        }

        var items = await query
            .OrderBy(c => c.DisplayOrder)
            .Select(c => new { c.Id, c.Code, c.Name, c.DisplayOrder, c.BadgeColor, c.IsActive })
            .ToListAsync();

        return Ok(items);
    }

    [HttpGet("need-levels")]
    public async Task<IActionResult> GetNeedLevels([FromQuery] bool includeInactive = false)
    {
        var query = _context.NeedLevels.AsQueryable();

        if (!includeInactive)
        {
            query = query.Where(c => c.IsActive);
        }

        var items = await query
            .OrderBy(c => c.Name)
            .Select(c => new { c.Id, c.Code, c.Name, c.IsActive })
            .ToListAsync();

        return Ok(items);
    }

    [HttpPost("need-levels")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> CreateNeedLevel([FromBody] CreateLookupDto dto)
    {
        var entity = new Domain.Entities.NeedLevel { Code = dto.Code?.ToUpper() ?? string.Empty, Name = dto.Name, IsActive = true };
        _context.NeedLevels.Add(entity);
        
        try
        {
            await _context.SaveChangesAsync();
            return Created($"/api/v1/lookups/need-levels/{entity.Id}", new { entity.Id, entity.Code, entity.Name, entity.IsActive });
        }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("IX_NeedLevels_Code") == true)
        {
            return Conflict(new ProblemDetails 
            { 
                Title = "Regra de Negócio Violada", 
                Detail = $"O Nível de Necessidade com o código '{dto.Code}' já existe.", 
                Status = 409 
            });
        }
    }

    [HttpPut("need-levels/{id}")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> UpdateNeedLevel(int id, [FromBody] CreateLookupDto dto)
    {
        var entity = await _context.NeedLevels.FindAsync(id);
        if (entity == null) return NotFound();

        // Historical Immutability Check
        if (await _context.Requests.AnyAsync(r => r.NeedLevelId == id))
        {
            return Conflict(new ProblemDetails
            {
                Title = "Regra de Negócio Violada",
                Detail = "Este registro já está em uso por pedidos históricos e não pode ser alterado. Por favor, desative-o e crie um novo para preservar o histórico.",
                Status = 409
            });
        }

        entity.Code = dto.Code?.ToUpper() ?? string.Empty;
        entity.Name = dto.Name;

        try
        {
            await _context.SaveChangesAsync();
            return NoContent();
        }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("IX_NeedLevels_Code") == true)
        {
            return Conflict(new ProblemDetails 
            { 
                Title = "Regra de Negócio Violada", 
                Detail = $"O Nível de Necessidade com o código '{dto.Code}' já existe.", 
                Status = 409 
            });
        }
    }

    [HttpPut("need-levels/{id}/toggle-active")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> ToggleNeedLevelActive(int id)
    {
        var entity = await _context.NeedLevels.FindAsync(id);
        if (entity == null) return NotFound();
        
        entity.IsActive = !entity.IsActive;
        await _context.SaveChangesAsync();
        return NoContent();
    }

    // Companies
    [HttpGet("companies")]
    public async Task<IActionResult> GetCompanies([FromQuery] bool includeInactive = false)
    {
        var query = _context.Companies.AsQueryable();
        if (!includeInactive) query = query.Where(c => c.IsActive);

        var items = await query
            .OrderBy(c => c.Name)
            .Select(c => new { c.Id, c.Name, c.Code, c.TaxId, c.IsActive, c.FinalApproverUserId })
            .ToListAsync();

        return Ok(items);
    }

    /// <summary>
    /// Structured 409 body for an internal-company NIF conflict. Carries a stable machine code and the
    /// conflicting company's id/name/NIF so the frontend can react (scroll, highlight, inline message)
    /// without parsing free text.
    /// </summary>
    private static ProblemDetails CompanyTaxIdConflict(Domain.Entities.Company conflict, string normTaxId)
    {
        var pd = new ProblemDetails
        {
            Title = "NIF já registado",
            Detail = $"Este NIF já está associado à empresa '{conflict.Name}'.",
            Status = 409
        };
        pd.Extensions["code"] = "COMPANY_TAX_ID_CONFLICT";
        pd.Extensions["field"] = "taxId";
        pd.Extensions["conflictCompanyId"] = conflict.Id;
        pd.Extensions["conflictCompanyName"] = conflict.Name;
        pd.Extensions["taxId"] = normTaxId;
        return pd;
    }

    [HttpPost("companies")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> CreateCompany([FromBody] CreateLookupDto dto)
    {
        // Internal company NIF — persisted normalized (canonical) and unique across companies.
        var normTaxId = AlplaPortal.Domain.Common.TaxIdNormalizer.NormalizeOrNull(dto.TaxId);
        if (normTaxId != null)
        {
            var conflict = await _context.Companies.FirstOrDefaultAsync(c => c.TaxId == normTaxId);
            if (conflict != null)
                return Conflict(CompanyTaxIdConflict(conflict, normTaxId));
        }

        var entity = new Domain.Entities.Company
        {
            Name = dto.Name,
            TaxId = normTaxId,
            IsActive = true,
            FinalApproverUserId = dto.FinalApproverUserId
        };
        _context.Companies.Add(entity);

        try
        {
            await _context.SaveChangesAsync();
            return Created($"/api/v1/lookups/companies/{entity.Id}", new { entity.Id, entity.Name, entity.Code, entity.TaxId, entity.IsActive, entity.FinalApproverUserId });
        }
        catch (DbUpdateException ex)
        {
            return StatusCode(500, new ProblemDetails { Title = "Erro ao criar Empresa", Detail = ex.InnerException?.Message ?? ex.Message });
        }
    }

    [HttpPut("companies/{id}")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> UpdateCompany(int id, [FromBody] CreateLookupDto dto)
    {
        var entity = await _context.Companies.FindAsync(id);
        if (entity == null) return NotFound();

        // Relaxed guard: block only if NAME changed AND there is historical data
        bool fundamentalFieldsChanged = entity.Name != dto.Name;
        
        if (fundamentalFieldsChanged && await _context.Requests.AnyAsync(r => r.CompanyId == id))
        {
            return Conflict(new ProblemDetails
            {
                Title = "Regra de Negócio Violada",
                Detail = "Este registro já possui pedidos vinculados. O nome não pode ser alterado para preservar a integridade do histórico. No entanto, o aprovador final pode ser atualizado normalmente.",
                Status = 409
            });
        }

        // Internal company NIF — normalize + enforce uniqueness across other companies.
        var normTaxId = AlplaPortal.Domain.Common.TaxIdNormalizer.NormalizeOrNull(dto.TaxId);
        if (normTaxId != null)
        {
            var conflict = await _context.Companies.FirstOrDefaultAsync(c => c.Id != id && c.TaxId == normTaxId);
            if (conflict != null)
                return Conflict(CompanyTaxIdConflict(conflict, normTaxId));
        }

        entity.Name = dto.Name;
        entity.TaxId = normTaxId;
        entity.FinalApproverUserId = dto.FinalApproverUserId;

        try
        {
            await _context.SaveChangesAsync();
            return NoContent();
        }
        catch (DbUpdateException ex)
        {
            return StatusCode(500, new ProblemDetails { Title = "Erro ao atualizar Empresa", Detail = ex.InnerException?.Message ?? ex.Message });
        }
    }

    [HttpPut("companies/{id}/toggle-active")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> ToggleCompanyActive(int id)
    {
        var entity = await _context.Companies.FindAsync(id);
        if (entity == null) return NotFound();
        
        entity.IsActive = !entity.IsActive;
        await _context.SaveChangesAsync();
        return NoContent();
    }

    // Contract Types
    [HttpGet("contract-types")]
    public async Task<IActionResult> GetContractTypes([FromQuery] bool includeInactive = false)
    {
        var query = _context.ContractTypes.AsQueryable();

        if (!includeInactive)
        {
            query = query.Where(t => t.IsActive);
        }

        var items = await query
            .OrderBy(t => t.DisplayOrder).ThenBy(t => t.Name)
            .Select(t => new { t.Id, t.Code, t.Name, t.IsActive })
            .ToListAsync();

        return Ok(items);
    }

    [HttpPost("contract-types")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> CreateContractType([FromBody] CreateLookupDto dto)
    {
        var entity = new Domain.Entities.ContractType 
        { 
            Code = dto.Code?.ToUpper() ?? string.Empty, 
            Name = dto.Name, 
            IsActive = true
        };
        _context.ContractTypes.Add(entity);
        
        try
        {
            await _context.SaveChangesAsync();
            return Created($"/api/v1/lookups/contract-types/{entity.Id}", new { entity.Id, entity.Code, entity.Name, entity.IsActive });
        }
        catch (DbUpdateException ex)
        {
            return StatusCode(500, new ProblemDetails { Title = "Erro ao criar Tipo de Contrato", Detail = ex.InnerException?.Message ?? ex.Message });
        }
    }

    [HttpPut("contract-types/{id}")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> UpdateContractType(int id, [FromBody] CreateLookupDto dto)
    {
        var entity = await _context.ContractTypes.FindAsync(id);
        if (entity == null) return NotFound();

        bool fundamentalFieldsChanged = entity.Name != dto.Name || (entity.Code != (dto.Code?.ToUpper() ?? string.Empty));
        
        if (fundamentalFieldsChanged && await _context.Contracts.AnyAsync(r => r.ContractTypeId == id))
        {
            return Conflict(new ProblemDetails
            {
                Title = "Regra de Negócio Violada",
                Detail = "Este registro já está em uso por contratos. O nome e o código não podem ser alterados para preservar a integridade do histórico.",
                Status = 409
            });
        }

        entity.Code = dto.Code?.ToUpper() ?? string.Empty;
        entity.Name = dto.Name;

        try
        {
            await _context.SaveChangesAsync();
            return NoContent();
        }
        catch (DbUpdateException ex)
        {
            return StatusCode(500, new ProblemDetails { Title = "Erro ao atualizar Tipo de Contrato", Detail = ex.InnerException?.Message ?? ex.Message });
        }
    }

    [HttpPut("contract-types/{id}/toggle-active")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> ToggleContractTypeActive(int id)
    {
        var entity = await _context.ContractTypes.FindAsync(id);
        if (entity == null) return NotFound();
        
        entity.IsActive = !entity.IsActive;
        await _context.SaveChangesAsync();
        return NoContent();
    }

    // Departments
    [HttpGet("departments")]
    public async Task<IActionResult> GetDepartments([FromQuery] bool includeInactive = false)
    {
        var query = _context.Departments.AsQueryable();

        if (!includeInactive)
        {
            query = query.Where(d => d.IsActive);
        }

        var items = await query
            .OrderBy(d => d.Name)
            .Select(d => new
            {
                d.Id, d.Code, d.Name, d.IsActive,
                // Phase C: single legacy responsible removed — expose the managers count
                // so the Master Data list can show configuration coverage.
                ManagerCount = d.Managers.Count(m => m.IsActive)
            })
            .ToListAsync();

        return Ok(items);
    }

    [HttpPost("departments")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> CreateDepartment([FromBody] CreateLookupDto dto)
    {
        var entity = new Domain.Entities.Department 
        { 
            Code = dto.Code?.ToUpper() ?? string.Empty, 
            Name = dto.Name, 
            IsActive = true
        };
        _context.Departments.Add(entity);
        
        try
        {
            await _context.SaveChangesAsync();
            return Created($"/api/v1/lookups/departments/{entity.Id}", new { entity.Id, entity.Code, entity.Name, entity.IsActive });
        }
        catch (DbUpdateException ex)
        {
            return StatusCode(500, new ProblemDetails { Title = "Erro ao criar Departamento", Detail = ex.InnerException?.Message ?? ex.Message });
        }
    }

    [HttpPut("departments/{id}")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> UpdateDepartment(int id, [FromBody] CreateLookupDto dto)
    {
        var entity = await _context.Departments.FindAsync(id);
        if (entity == null) return NotFound();

        // Relaxed guard: block only if NAME or CODE changed AND there is historical data
        bool fundamentalFieldsChanged = entity.Name != dto.Name || (entity.Code != (dto.Code?.ToUpper() ?? string.Empty));
        
        if (fundamentalFieldsChanged && await _context.Requests.AnyAsync(r => r.DepartmentId == id))
        {
            return Conflict(new ProblemDetails
            {
                Title = "Regra de Negócio Violada",
                Detail = "Este registro já possui pedidos vinculados. O nome e o código não podem ser alterados para preservar a integridade do histórico. Os managers de aprovação podem ser geridos normalmente na grade abaixo.",
                Status = 409
            });
        }

        entity.Code = dto.Code?.ToUpper() ?? string.Empty;
        entity.Name = dto.Name;

        try
        {
            await _context.SaveChangesAsync();
            return NoContent();
        }
        catch (DbUpdateException ex)
        {
            return StatusCode(500, new ProblemDetails { Title = "Erro ao atualizar Departamento", Detail = ex.InnerException?.Message ?? ex.Message });
        }
    }

    [HttpPut("departments/{id}/toggle-active")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> ToggleDepartmentActive(int id)
    {
        var entity = await _context.Departments.FindAsync(id);
        if (entity == null) return NotFound();

        entity.IsActive = !entity.IsActive;
        await _context.SaveChangesAsync();
        return NoContent();
    }

    // ── Department Managers (área de aprovação por departamento + planta) ──
    // DepartmentManagers are the ONLY configuration for area/HR responsibility
    // (per plant, or global with PlantId NULL). Legacy single responsible removed in Phase C.

    [HttpGet("departments/{id}/managers")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> GetDepartmentManagers(int id)
    {
        if (!await _context.Departments.AnyAsync(d => d.Id == id)) return NotFound();
        return Ok(await _departmentManagers.ListAsync(id));
    }

    /// <summary>
    /// Adds a manager. Rule D3: missing visibility scopes (UserDepartmentScope +
    /// UserPlantScope — all active plants for a global manager) are auto-created in
    /// the same transaction and reported back for the UI confirmation.
    /// </summary>
    [HttpPost("departments/{id}/managers")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> AddDepartmentManager(int id, [FromBody] AddDepartmentManagerDto dto)
    {
        try
        {
            var result = await _departmentManagers.AddAsync(id, dto.UserId!.Value, dto.PlantId);
            return Created($"/api/v1/lookups/departments/{id}/managers/{result.Manager.Id}", result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new ProblemDetails { Title = "Erro de Validação", Detail = ex.Message, Status = 400 });
        }
    }

    [HttpPut("departments/{id}/managers/{managerId}/toggle-active")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> ToggleDepartmentManagerActive(int id, int managerId)
    {
        var newState = await _departmentManagers.ToggleActiveAsync(id, managerId);
        if (newState == null) return NotFound();
        return Ok(new { IsActive = newState.Value });
    }

    /// <summary>Removes the manager row. Visibility scopes are intentionally kept (D3).</summary>
    [HttpDelete("departments/{id}/managers/{managerId}")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> RemoveDepartmentManager(int id, int managerId)
    {
        var removed = await _departmentManagers.RemoveAsync(id, managerId);
        if (!removed) return NotFound();
        return NoContent();
    }

    // Plants
    [HttpGet("plants")]
    public async Task<IActionResult> GetPlants([FromQuery] int? companyId, [FromQuery] bool includeInactive = false)
    {
        var query = _context.Plants.AsQueryable();

        if (companyId.HasValue)
        {
            query = query.Where(p => p.CompanyId == companyId.Value);
        }

        if (!includeInactive)
        {
            query = query.Where(p => p.IsActive);
        }

        var items = await query
            .OrderBy(p => p.Name)
            .Select(p => new { p.Id, p.Code, p.Name, CompanyName = p.Company.Name, p.IsActive, CompanyId = p.CompanyId })
            .ToListAsync();

        return Ok(items);
    }

    [HttpPost("plants")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> CreatePlant([FromBody] CreateLookupDto dto)
    {
        if (dto.CompanyId == 0)
        {
            return BadRequest(new ProblemDetails { Title = "Erro de Validação", Detail = "O campo Empresa é obrigatório para Plantas." });
        }

        var entity = new Domain.Entities.Plant 
        { 
            Code = dto.Code?.ToUpper() ?? string.Empty, 
            Name = dto.Name, 
            CompanyId = dto.CompanyId,
            IsActive = true 
        };
        _context.Plants.Add(entity);
        
        try
        {
            await _context.SaveChangesAsync();
            return Created($"/api/v1/lookups/plants/{entity.Id}", new { entity.Id, entity.Code, entity.Name, entity.IsActive });
        }
        catch (DbUpdateException ex)
        {
            return StatusCode(500, new ProblemDetails { Title = "Erro ao criar Planta", Detail = ex.InnerException?.Message ?? ex.Message });
        }
    }

    [HttpPut("plants/{id}")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> UpdatePlant(int id, [FromBody] CreateLookupDto dto)
    {
        var entity = await _context.Plants.FindAsync(id);
        if (entity == null) return NotFound();

        if (await _context.Requests.AnyAsync(r => r.PlantId == id))
        {
            return Conflict(new ProblemDetails
            {
                Title = "Regra de Negócio Violada",
                Detail = "Este registro já está em uso por pedidos históricos e não pode ser alterado. Por favor, desative-o e crie um novo para preservar o histórico.",
                Status = 409
            });
        }

        entity.Code = dto.Code?.ToUpper() ?? string.Empty;
        entity.Name = dto.Name;
        entity.CompanyId = dto.CompanyId;

        try
        {
            await _context.SaveChangesAsync();
            return NoContent();
        }
        catch (DbUpdateException ex)
        {
            return StatusCode(500, new ProblemDetails { Title = "Erro ao atualizar Planta", Detail = ex.InnerException?.Message ?? ex.Message });
        }
    }

    [HttpPut("plants/{id}/toggle-active")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> TogglePlantActive(int id)
    {
        var entity = await _context.Plants.FindAsync(id);
        if (entity == null) return NotFound();
        
        entity.IsActive = !entity.IsActive;
        await _context.SaveChangesAsync();
        return NoContent();
    }

    // Suppliers
    [HttpGet("suppliers")]
    public async Task<IActionResult> GetSuppliers([FromQuery] bool includeInactive = false, [FromQuery] string? search = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 15)
    {
        var query = _context.Suppliers.AsQueryable();

        if (!includeInactive)
        {
            query = query.Where(s => s.IsActive);
        }

        if (!string.IsNullOrEmpty(search))
        {
            var normalizedQ = search.Trim().ToLower();
            query = query.Where(s => s.Name.ToLower().Contains(normalizedQ) || 
                                     (s.TaxId != null && s.TaxId.ToLower().Contains(normalizedQ)) || 
                                     (s.PrimaveraCode != null && s.PrimaveraCode.ToLower().Contains(normalizedQ)) ||
                                     (s.PortalCode != null && s.PortalCode.ToLower().Contains(normalizedQ)));
        }

        var totalCount = await query.CountAsync();

        var items = await query
            .OrderBy(s => s.Name)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(s => new { s.Id, s.PortalCode, s.PrimaveraCode, s.Name, s.TaxId, s.IsActive })
            .ToListAsync();

        return Ok(new Application.DTOs.Common.PagedResult<object>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        });
    }

    /// <summary>
    /// Supplier autocomplete.
    /// </summary>
    ///
    /// <param name="excludeInternal">
    /// Opt-in, used by payable-supplier contexts (the PAYMENT source-document supplier field).
    /// Internal ALPLA legal entities are then removed from the results, because they can never be
    /// the entity a payment request owes money to.
    ///
    /// <para>Off by default and deliberately so: these entities are legitimately referenced
    /// elsewhere in the Portal — the supplier master itself lists them, and
    /// <c>ALPLA ANGOLA SOPRO, LDA</c> arrives from the Primavera sync — so this narrows one picker
    /// rather than hiding rows globally.</para>
    /// </param>
    [HttpGet("suppliers/search")]
    public async Task<IActionResult> SearchSuppliers(
        [FromQuery] string? q, [FromQuery] int take = 20, [FromQuery] bool excludeInternal = false)
    {
        var queryable = _context.Suppliers.Where(s => s.IsActive);

        if (!string.IsNullOrWhiteSpace(q) && q.Length >= 1)
        {
            var queryText = q.ToUpper();
            queryable = queryable.Where(s =>
                (s.PortalCode != null && s.PortalCode.Contains(queryText)) ||
                (s.PrimaveraCode != null && s.PrimaveraCode.Contains(queryText)) ||
                (s.TaxId != null && s.TaxId.Contains(queryText)) ||
                s.Name.ToUpper().Contains(queryText)
            );
        }
        else
        {
            // If empty or too short, just take the first few for the initial dropdown view
            take = 5;
        }

        // Over-fetch before filtering so removing an internal row does not silently shrink the
        // dropdown below what the user asked for.
        var fetch = excludeInternal ? Math.Min(take * 2 + 5, 200) : take;

        var results = await queryable
            .OrderBy(s => s.Name)
            .Take(fetch)
            .Select(s => new { s.Id, s.PortalCode, s.PrimaveraCode, s.Name, s.TaxId, s.RegistrationStatus })
            .ToListAsync();

        if (excludeInternal)
        {
            var companies = await _internalCompanies.GetInternalCompaniesAsync();
            results = results
                .Where(s => InternalCompanyPolicy.Resolve(s.Name, s.TaxId, companies) == null)
                .ToList();
        }

        return Ok(results.Take(take));
    }

    [HttpGet("suppliers/check-uniqueness")]
    public async Task<IActionResult> CheckSupplierUniqueness(
        [FromQuery] string? name, 
        [FromQuery] string? primaveraCode, 
        [FromQuery] int? excludeId)
    {
        bool nameExists = false;
        bool primaveraExists = false;

        if (!string.IsNullOrWhiteSpace(name))
        {
            var normalizedName = name.Trim().ToUpper();
            nameExists = await _context.Suppliers
                .AnyAsync(s => s.Id != excludeId && s.Name.ToUpper() == normalizedName);
        }

        if (!string.IsNullOrWhiteSpace(primaveraCode))
        {
            var normalizedCode = primaveraCode.Trim().ToUpper();
            primaveraExists = await _context.Suppliers
                .AnyAsync(s => s.Id != excludeId && s.PrimaveraCode != null && s.PrimaveraCode.ToUpper() == normalizedCode);
        }

        return Ok(new 
        { 
            isNameDuplicate = nameExists, 
            isPrimaveraDuplicate = primaveraExists 
        });
    }

    // ─── Shared helpers for the supplier endpoints ───

    private Guid? GetActorId()
    {
        var raw = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var g) ? g : (Guid?)null;
    }

    /// <summary>
    /// Contextual authorization for creating a DRAFT supplier from the payment-OCR flow.
    /// Grants: users with an existing general supplier-create role, OR users who can create Payment
    /// requests (mirrors CreateRequest — at least one plant scope AND one department scope).
    /// This grants ONLY DRAFT creation via the contextual endpoint — no general/administrative access.
    /// </summary>
    private async Task<bool> CanCreateSupplierContextuallyAsync(Guid actorId)
    {
        if (User.IsInRole("System Administrator") || User.IsInRole("Buyer") || User.IsInRole("Finance")
            || User.IsInRole("Contracts") || User.IsInRole("Local Manager"))
            return true;

        var hasPlantScope = await _context.UserPlantScopes.AnyAsync(ups => ups.UserId == actorId);
        var hasDeptScope = await _context.UserDepartmentScopes.AnyAsync(uds => uds.UserId == actorId);
        return hasPlantScope && hasDeptScope;
    }

    private static object? SupplierBody(SupplierSummaryDto? s)
        => s == null ? null : new { s.Id, s.Name, s.TaxId, s.PortalCode, s.PrimaveraCode, s.IsActive, s.RegistrationStatus };

    private static object ResultBody(SupplierCreationResult r) => new
    {
        code = r.Code,
        status = r.Status.ToString(),
        message = r.Message,
        supplier = SupplierBody(r.Supplier),
        candidates = r.Candidates.Select(SupplierBody).ToList(),
        internalCompany = r.InternalCompanyId == null ? null
            : new { id = r.InternalCompanyId, name = r.InternalCompanyName, taxId = r.InternalCompanyTaxId },
        internalCompanyMatchedByName = r.InternalCompanyMatchedByName
    };

    /// <summary>
    /// General admin/buyer supplier creation. Preserves the existing behavior (only hard NIF/name
    /// conflicts block — no soft "suspected duplicate" prompt) by confirming through the shared service.
    /// </summary>
    [HttpPost("suppliers")]
    [Authorize(Roles = "System Administrator,Buyer,Finance,Contracts,Local Manager")]
    public async Task<IActionResult> CreateSupplier([FromBody] CreateSupplierDto dto)
    {
        var actorId = GetActorId();
        if (actorId == null) return Unauthorized();

        var result = await _supplierCreation.CreateAsync(new SupplierCreationInput
        {
            Name = dto.Name ?? string.Empty,
            TaxId = dto.TaxId,
            PrimaveraCode = dto.PrimaveraCode,
            Origin = "MANUAL",
            ConfirmCreateDespiteDuplicate = true // admin flow blocks only on hard NIF/name conflicts (unchanged)
        }, actorId.Value);

        switch (result.Status)
        {
            case SupplierCreationStatus.Created:
                return Created($"/api/v1/lookups/suppliers/{result.Supplier!.Id}", new
                {
                    result.Supplier.Id, result.Supplier.PortalCode, result.Supplier.PrimaveraCode,
                    result.Supplier.Name, result.Supplier.TaxId, result.Supplier.IsActive, result.Supplier.RegistrationStatus
                });
            case SupplierCreationStatus.Conflict:
            case SupplierCreationStatus.DuplicateSuspected:
            case SupplierCreationStatus.InternalCompanyTaxId:
                return Conflict(ResultBody(result));
            case SupplierCreationStatus.Invalid:
                return BadRequest(new ProblemDetails { Title = "Dados inválidos", Detail = result.Message, Status = 400 });
            default:
                return StatusCode(500, new ProblemDetails { Title = "Erro ao criar Fornecedor", Detail = result.Message ?? "Erro inesperado ao criar o fornecedor.", Status = 500 });
        }
    }

    /// <summary>
    /// Authoritative supplier match for the frontend (no writes). Returns whether a supplier already
    /// exists (active/inactive), a suspected duplicate, or nothing (creation allowed). The frontend
    /// must NOT decide "does not exist" from a paginated search — it uses this result.
    /// </summary>
    [HttpGet("suppliers/match")]
    [Authorize]
    public async Task<IActionResult> MatchSupplier([FromQuery] string? name, [FromQuery] string? taxId)
    {
        // Restrict to the same audience as contextual creation (general supplier roles OR users who can
        // create Payment requests) — the authoritative match must not be broader than who may act on it.
        var actorId = GetActorId();
        if (actorId == null) return Unauthorized();
        if (!await CanCreateSupplierContextuallyAsync(actorId.Value))
            return StatusCode(403, new ProblemDetails
            {
                Title = "Acesso Proibido",
                Detail = "Você não tem autorização para consultar correspondência de fornecedores neste fluxo.",
                Status = 403
            });

        var result = await _supplierCreation.MatchAsync(name, taxId);
        return Ok(ResultBody(result));
    }

    /// <summary>
    /// Contextual supplier creation from the Payment OCR flow (no requestId — OCR runs before POST /requests).
    /// Creates ONLY a DRAFT supplier (Origin = PAYMENT_OCR), never PrimaveraCode/administrative fields.
    /// Authorized for users who can create Payment requests (see CanCreateSupplierContextuallyAsync).
    /// </summary>
    [HttpPost("suppliers/from-payment-ocr")]
    [Authorize]
    public async Task<IActionResult> CreateSupplierFromPaymentOcr([FromBody] CreateSupplierFromPaymentOcrDto dto)
    {
        var actorId = GetActorId();
        if (actorId == null) return Unauthorized();

        if (!await CanCreateSupplierContextuallyAsync(actorId.Value))
            return StatusCode(403, new ProblemDetails
            {
                Title = "Acesso Proibido",
                Detail = "Você não tem autorização para criar fornecedores. Esta ação requer permissão para criar solicitações de Pagamento.",
                Status = 403
            });

        var result = await _supplierCreation.CreateAsync(new SupplierCreationInput
        {
            Name = dto.Name ?? string.Empty,
            TaxId = dto.TaxId,
            Address = dto.Address,
            ContactName = dto.ContactName,
            ContactEmail = dto.ContactEmail,
            ContactPhone = dto.ContactPhone,
            Origin = "PAYMENT_OCR",
            ConfirmCreateDespiteDuplicate = dto.ConfirmCreateDespiteDuplicate,
            ExtractedName = dto.ExtractedName ?? dto.Name,
            ExtractedTaxId = dto.ExtractedTaxId ?? dto.TaxId,
            InternalCompanyTaxIdExtracted = dto.InternalCompanyTaxIdExtracted,
            RejectedSuggestedSupplierId = dto.RejectedSuggestedSupplierId
            // PrimaveraCode / RegistrationStatus / IsActive intentionally NOT accepted here.
        }, actorId.Value);

        return result.Status switch
        {
            SupplierCreationStatus.Created => Created($"/api/v1/lookups/suppliers/{result.Supplier!.Id}", ResultBody(result)),
            SupplierCreationStatus.Conflict => Conflict(ResultBody(result)),
            SupplierCreationStatus.DuplicateSuspected => Conflict(ResultBody(result)),
            SupplierCreationStatus.InternalCompanyTaxId => Conflict(ResultBody(result)),
            SupplierCreationStatus.Invalid => BadRequest(ResultBody(result)),
            _ => StatusCode(500, ResultBody(result))
        };
    }

    [HttpPut("suppliers/{id}")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> UpdateSupplier(int id, [FromBody] CreateSupplierDto dto)
    {
        var entity = await _context.Suppliers.FindAsync(id);
        if (entity == null) return NotFound();

        // Historical Immutability Check - only block if fundamental properties change that could break references
        // But here we'll allow name/code updates if not in use yet, or just follow the rule for others.
        // Actually, user only asked for uniqueness and auto-generation.
        
        // Block portal code edit - always keep the original
        // entity.PortalCode stays as is

        entity.PrimaveraCode = dto.PrimaveraCode?.Trim().ToUpper();
        entity.Name = dto.Name.Trim();
        entity.TaxId = dto.TaxId?.Trim();

        try
        {
            await _context.SaveChangesAsync();
            return NoContent();
        }
        catch (DbUpdateException ex)
        {
            return StatusCode(500, new ProblemDetails { Title = "Erro ao atualizar Fornecedor", Detail = ex.InnerException?.Message ?? ex.Message });
        }
    }

    [HttpPut("suppliers/{id}/toggle-active")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> ToggleSupplierActive(int id)
    {
        var entity = await _context.Suppliers.FindAsync(id);
        if (entity == null) return NotFound();
        
        entity.IsActive = !entity.IsActive;
        await _context.SaveChangesAsync();
        return NoContent();
    }

    // ─── Ficha de Fornecedor Endpoints ───

    /// <summary>
    /// List supplier fichas with pagination, search, and status filter.
    /// Returns KPI summary counts per registration status.
    /// </summary>
    [HttpGet("suppliers/fichas")]
    [Authorize(Roles = "System Administrator,Buyer,Finance,Contracts,Local Manager")]
    public async Task<IActionResult> GetSupplierFichas(
        [FromQuery] string? search,
        [FromQuery] string? status,
        [FromQuery] string? origin,
        [FromQuery] string? sortBy,
        [FromQuery] string? sortDir,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 15)
    {
        var query = _context.Suppliers
            .Include(s => s.Documents.Where(d => !d.IsDeleted))
            .AsNoTracking()
            .AsQueryable();

        // Search filter
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(s =>
                s.Name.ToLower().Contains(term) ||
                (s.TaxId != null && s.TaxId.ToLower().Contains(term)) ||
                (s.PortalCode != null && s.PortalCode.ToLower().Contains(term)) ||
                (s.PrimaveraCode != null && s.PrimaveraCode.ToLower().Contains(term))
            );
        }

        // Status filter
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(s => s.RegistrationStatus == status);
        }

        // Origin filter
        if (!string.IsNullOrWhiteSpace(origin))
        {
            query = query.Where(s => s.Origin == origin);
        }

        // KPI counts (before pagination)
        var allStatuses = await _context.Suppliers.AsNoTracking()
            .GroupBy(s => s.RegistrationStatus)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync();

        var totalAll = allStatuses.Sum(s => s.Count);
        var kpi = new
        {
            total = totalAll,
            draft = allStatuses.FirstOrDefault(s => s.Status == "DRAFT")?.Count ?? 0,
            pendingCompletion = allStatuses.FirstOrDefault(s => s.Status == "PENDING_COMPLETION")?.Count ?? 0,
            active = allStatuses.FirstOrDefault(s => s.Status == "ACTIVE")?.Count ?? 0,
            suspended = allStatuses.FirstOrDefault(s => s.Status == "SUSPENDED")?.Count ?? 0,
            blocked = allStatuses.FirstOrDefault(s => s.Status == "BLOCKED")?.Count ?? 0
        };

        // Sorting
        query = (sortBy?.ToLower(), sortDir?.ToLower()) switch
        {
            ("name", "asc") => query.OrderBy(s => s.Name),
            ("name", "desc") => query.OrderByDescending(s => s.Name),
            ("createdat", "asc") => query.OrderBy(s => s.CreatedAtUtc),
            ("createdat", "desc") => query.OrderByDescending(s => s.CreatedAtUtc),
            ("status", "asc") => query.OrderBy(s => s.RegistrationStatus),
            ("status", "desc") => query.OrderByDescending(s => s.RegistrationStatus),
            _ => query.OrderByDescending(s => s.CreatedAtUtc)
        };

        var totalCount = await query.CountAsync();
        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(s => new
            {
                s.Id,
                s.PortalCode,
                s.PrimaveraCode,
                s.Name,
                s.TaxId,
                s.RegistrationStatus,
                s.Origin,
                s.IsActive,
                s.CreatedAtUtc,
                s.Address,
                s.ContactName1,
                s.ContactEmail1,
                s.BankIban,
                s.PaymentTerms,
                s.PaymentMethod,
                documentCount = s.Documents.Count(d => !d.IsDeleted),
                requiredDocTypes = new[] { "CONTRIBUINTE", "CERTIDAO_COMERCIAL", "DIARIO_REPUBLICA", "ALVARA" },
                uploadedDocTypes = s.Documents
                    .Where(d => !d.IsDeleted)
                    .Select(d => d.DocumentType)
                    .Distinct()
                    .ToList(),
                missingDocCount = 4 - s.Documents.Where(d => !d.IsDeleted).Select(d => d.DocumentType).Distinct().Count()
            })
            .ToListAsync();

        return Ok(new { items, totalCount, page, pageSize, kpi });
    }

    /// <summary>
    /// Get full supplier ficha detail including documents.
    /// </summary>
    [HttpGet("suppliers/{id}/ficha")]
    [Authorize(Roles = "System Administrator,Buyer,Finance,Contracts,Local Manager")]
    public async Task<IActionResult> GetSupplierFicha(int id)
    {
        var supplier = await _context.Suppliers
            .Include(s => s.Documents.Where(d => !d.IsDeleted))
                .ThenInclude(d => d.UploadedByUser)
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id);

        if (supplier == null) return NotFound();

        // Phase 3D: server-side view authority (request-scoped for Buyer). The resolved capability set is
        // returned so the page/drawer can hide or read-only-present controls the caller cannot use.
        var capabilities = await ResolveSupplierCapabilitiesAsync(id);
        if (!capabilities.CanView) return Forbid();

        var result = new
        {
            supplier.Id,
            supplier.PortalCode,
            supplier.PrimaveraCode,
            supplier.Name,
            supplier.TaxId,
            supplier.Address,
            supplier.RegistrationStatus,
            supplier.Origin,
            supplier.IsActive,

            // Contact 1
            supplier.ContactName1,
            supplier.ContactRole1,
            supplier.ContactPhone1,
            supplier.ContactEmail1,

            // Contact 2
            supplier.ContactName2,
            supplier.ContactRole2,
            supplier.ContactPhone2,
            supplier.ContactEmail2,

            // Banking
            supplier.BankAccountNumber,
            supplier.BankIban,
            supplier.BankSwift,

            // Commercial
            supplier.PaymentTerms,
            supplier.PaymentMethod,

            // Audit
            supplier.CreatedAtUtc,
            supplier.CreatedByUserId,
            supplier.UpdatedAtUtc,
            supplier.UpdatedByUserId,
            supplier.Notes,

            // Documents
            documents = supplier.Documents.Select(d => new
            {
                d.Id,
                d.DocumentType,
                d.FileName,
                d.ContentType,
                d.FileSizeBytes,
                d.UploadedAtUtc,
                uploadedByUserName = d.UploadedByUser?.FullName ?? "Desconhecido"
            }).OrderBy(d => d.DocumentType).ToList(),

            // Document completeness
            requiredDocTypes = new[] { "CONTRIBUINTE", "CERTIDAO_COMERCIAL", "DIARIO_REPUBLICA", "ALVARA" },
            uploadedDocTypes = supplier.Documents.Select(d => d.DocumentType).Distinct().ToList(),

            // Phase 3D — resolved capabilities (presentation only; every write re-checks server-side).
            capabilities
        };

        return Ok(result);
    }

    /// <summary>
    /// Update extended supplier ficha fields.
    /// </summary>
    [HttpPut("suppliers/{id}/ficha")]
    [Authorize(Roles = "System Administrator,Buyer,Finance,Contracts,Local Manager")]
    public async Task<IActionResult> UpdateSupplierFicha(int id, [FromBody] UpdateSupplierFichaDto dto)
    {
        var entity = await _context.Suppliers.FindAsync(id);
        if (entity == null) return NotFound();

        var actorId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

        // Phase 3D: field-level authorization. A caller may only write the field groups their capability
        // set permits (Buyer = operational-only). No edit capability at all → 403.
        var caps = await ResolveSupplierCapabilitiesAsync(id);
        if (!caps.CanEditAnyField) return Forbid();

        // Explicit rejection (Layer B.1): if the payload ATTEMPTS to change a field group the caller may
        // not edit, reject the whole request with 403 rather than silently applying a partial update. A
        // field is an "attempt" only when a non-null value is supplied that differs from what is stored —
        // so a form that merely echoes existing values, or omits a group, is not a violation. This
        // guarantees no forbidden value is ever persisted and never returns a misleading success.
        var violation = AlplaPortal.Api.Authorization.SupplierFichaFieldGuard.FindForbiddenMutation(entity, dto, caps);
        if (violation != null)
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Title = "Alteração não permitida",
                Detail = $"O seu perfil não pode alterar: {violation}.",
                Status = StatusCodes.Status403Forbidden
            });

        // NIF uniqueness guard — only when the caller may actually change the NIF.
        if (caps.CanEditTaxLegal && !string.IsNullOrWhiteSpace(dto.TaxId))
        {
            var existingByNif = await _context.Suppliers
                .FirstOrDefaultAsync(s => s.TaxId == dto.TaxId.Trim() && s.Id != id);
            if (existingByNif != null)
            {
                return Conflict(new ProblemDetails
                {
                    Title = "NIF já registado",
                    Detail = $"O NIF '{dto.TaxId.Trim()}' já está atribuído ao fornecedor: {existingByNif.Name} ({existingByNif.PortalCode}).",
                    Status = 409
                });
            }
        }

        // Identity master data (name + Primavera code).
        if (caps.CanEditGeneralIdentity)
        {
            entity.Name = dto.Name?.Trim() ?? entity.Name;
            entity.PrimaveraCode = dto.PrimaveraCode?.Trim().ToUpper();
        }
        if (caps.CanEditTaxLegal) entity.TaxId = dto.TaxId?.Trim();
        if (caps.CanEditAddress) entity.Address = dto.Address?.Trim();

        if (caps.CanEditContacts)
        {
            entity.ContactName1 = dto.ContactName1?.Trim();
            entity.ContactRole1 = dto.ContactRole1?.Trim();
            entity.ContactPhone1 = dto.ContactPhone1?.Trim();
            entity.ContactEmail1 = dto.ContactEmail1?.Trim();

            entity.ContactName2 = dto.ContactName2?.Trim();
            entity.ContactRole2 = dto.ContactRole2?.Trim();
            entity.ContactPhone2 = dto.ContactPhone2?.Trim();
            entity.ContactEmail2 = dto.ContactEmail2?.Trim();
        }

        if (caps.CanEditBanking)
        {
            entity.BankAccountNumber = dto.BankAccountNumber?.Trim();
            entity.BankIban = dto.BankIban?.Trim();
            entity.BankSwift = dto.BankSwift?.Trim();
        }

        if (caps.CanEditCommercialTerms)
        {
            entity.PaymentTerms = dto.PaymentTerms?.Trim();
            entity.PaymentMethod = dto.PaymentMethod?.Trim();
        }

        if (caps.CanEditObservations) entity.Notes = dto.Notes?.Trim();

        entity.UpdatedAtUtc = DateTime.UtcNow;
        entity.UpdatedByUserId = actorId;

        try
        {
            await _context.SaveChangesAsync();
            return NoContent();
        }
        catch (DbUpdateException ex)
        {
            return StatusCode(500, new ProblemDetails { Title = "Erro ao atualizar Ficha", Detail = ex.InnerException?.Message ?? ex.Message });
        }
    }

    /// <summary>
    /// Change supplier registration status.
    /// Validates transitions per SupplierConstants.AllowedTransitions.
    /// Completeness validation enforced for transitions to PENDING_APPROVAL.
    /// </summary>
    [HttpPut("suppliers/{id}/status")]
    // Phase 3D security fix: governance lifecycle (suspend/block/reactivate) is NOT a Buyer or Local
    // Manager capability. Both are removed from the role gate; the capability assertion below is
    // defense-in-depth against any future gate widening.
    [Authorize(Roles = "System Administrator,Finance,Contracts")]
    public async Task<IActionResult> UpdateSupplierStatus(int id, [FromBody] UpdateSupplierStatusDto dto)
    {
        var entity = await _context.Suppliers
            .Include(s => s.Documents.Where(d => !d.IsDeleted))
            .FirstOrDefaultAsync(s => s.Id == id);
        if (entity == null) return NotFound();

        var statusCaps = await ResolveSupplierCapabilitiesAsync(id);
        if (!statusCaps.CanChangeStatus) return Forbid();

        if (!Domain.Constants.SupplierConstants.AllowedTransitions.TryGetValue(entity.RegistrationStatus, out var validTargets) ||
            !validTargets.Contains(dto.NewStatus))
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Transição Inválida",
                Detail = $"Não é possível alterar o estado de '{entity.RegistrationStatus}' para '{dto.NewStatus}'.",
                Status = 400
            });
        }

        // Completeness validation for approval submission
        if (dto.NewStatus == "PENDING_APPROVAL")
        {
            var completeness = BuildCompletenessReport(entity);
            if (!completeness.IsComplete)
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Ficha Incompleta",
                    Detail = $"Para submeter para aprovação, preencha: {string.Join(", ", completeness.MissingItems)}.",
                    Status = 400
                });
            }
        }

        var actorId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var previousStatus = entity.RegistrationStatus;
        entity.RegistrationStatus = dto.NewStatus;
        entity.UpdatedAtUtc = DateTime.UtcNow;
        entity.UpdatedByUserId = actorId;

        // Record audit trail
        var historyEvent = new Domain.Entities.SupplierStatusHistory
        {
            SupplierId = entity.Id,
            EventType = Domain.Constants.SupplierConstants.HistoryEventTypes.StatusChanged,
            FromStatusCode = previousStatus,
            ToStatusCode = dto.NewStatus,
            Comment = dto.Comment ?? string.Empty,
            OccurredAtUtc = DateTime.UtcNow,
            ActorUserId = Guid.Parse(actorId!)
        };
        _context.SupplierStatusHistories.Add(historyEvent);

        await _context.SaveChangesAsync();
        return Ok(new { entity.Id, entity.RegistrationStatus });
    }

    /// <summary>
    /// Upload a required document for a supplier ficha.
    /// </summary>
    [HttpPost("suppliers/{id}/documents")]
    [Authorize(Roles = "System Administrator,Buyer,Finance,Contracts,Local Manager")]
    public async Task<IActionResult> UploadSupplierDocument(int id, [FromForm] IFormFile file, [FromForm] string documentType)
    {
        var supplier = await _context.Suppliers.FindAsync(id);
        if (supplier == null) return NotFound();

        var docCaps = await ResolveSupplierCapabilitiesAsync(id);
        if (!docCaps.CanUploadDocuments) return Forbid();

        var validTypes = new[] { "CONTRIBUINTE", "CERTIDAO_COMERCIAL", "DIARIO_REPUBLICA", "ALVARA" };
        if (!validTypes.Contains(documentType))
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Tipo de Documento Inválido",
                Detail = $"Tipo '{documentType}' não é válido. Tipos aceites: {string.Join(", ", validTypes)}.",
                Status = 400
            });
        }

        if (file == null || file.Length == 0)
            return BadRequest("Nenhum arquivo enviado.");

        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        var allowedExts = new[] { ".pdf", ".jpg", ".jpeg", ".png", ".doc", ".docx" };
        if (!allowedExts.Contains(extension))
        {
            return BadRequest($"Extensão não permitida: {extension}. Permitidos: {string.Join(", ", allowedExts)}.");
        }

        if (file.Length > 10 * 1024 * 1024) // 10 MB limit
        {
            return BadRequest("O ficheiro excede o limite de 10MB.");
        }

        // Storage path: PersistentStorageArea.Suppliers (deterministic, same area for upload & download)
        var storageResolver = HttpContext.RequestServices.GetRequiredService<AlplaPortal.Application.Interfaces.Storage.IPersistentStoragePathResolver>();
        var storagePath = storageResolver.ResolveSubdirectoryPath(AlplaPortal.Application.Interfaces.Storage.PersistentStorageArea.Suppliers, id.ToString());
        if (!Directory.Exists(storagePath)) Directory.CreateDirectory(storagePath);

        var fileId = Guid.NewGuid();
        var storageFileName = $"{fileId}{extension}";
        var relativeStoragePath = $"suppliers/{id}/{storageFileName}";
        var filePath = storageResolver.ResolveFilePath(AlplaPortal.Application.Interfaces.Storage.PersistentStorageArea.Suppliers, relativeStoragePath);

        string fileHash;
        using (var stream = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await file.CopyToAsync(stream);
        }
        using (var streamForHash = new FileStream(filePath, FileMode.Open, FileAccess.Read))
        using (var sha256 = System.Security.Cryptography.SHA256.Create())
        {
            var hashBytes = await sha256.ComputeHashAsync(streamForHash);
            fileHash = BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
        }

        var actorId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);

        // Soft-delete any existing document of the same type (replace behavior)
        var existing = await _context.SupplierDocuments
            .Where(d => d.SupplierId == id && d.DocumentType == documentType && !d.IsDeleted)
            .ToListAsync();
        foreach (var old in existing)
        {
            old.IsDeleted = true;
            old.DeletedAtUtc = DateTime.UtcNow;
            old.DeletedByUserId = actorId;
        }

        var doc = new Domain.Entities.SupplierDocument
        {
            Id = fileId,
            SupplierId = id,
            DocumentType = documentType,
            FileName = file.FileName,
            StoragePath = $"suppliers/{id}/{storageFileName}",
            ContentType = file.ContentType,
            FileSizeBytes = file.Length,
            FileHash = fileHash,
            UploadedAtUtc = DateTime.UtcNow,
            UploadedByUserId = actorId
        };

        _context.SupplierDocuments.Add(doc);
        supplier.UpdatedAtUtc = DateTime.UtcNow;
        supplier.UpdatedByUserId = actorId.ToString();

        await _context.SaveChangesAsync();

        return Ok(new { doc.Id, doc.DocumentType, doc.FileName, doc.FileSizeBytes, doc.UploadedAtUtc });
    }

    /// <summary>
    /// Download a supplier document by ID.
    /// </summary>
    [HttpGet("suppliers/documents/{documentId}/download")]
    [Authorize(Roles = "System Administrator,Buyer,Finance,Contracts,Local Manager")]
    public async Task<IActionResult> DownloadSupplierDocument(Guid documentId)
    {
        var doc = await _context.SupplierDocuments
            .FirstOrDefaultAsync(d => d.Id == documentId && !d.IsDeleted);
        if (doc == null) return NotFound();

        // Phase 3D: request-scoped view authority (documents are keyed only by id; resolve the owning
        // supplier to apply the same access rule as the ficha).
        var dlCaps = await ResolveSupplierCapabilitiesAsync(doc.SupplierId);
        if (!dlCaps.CanView) return Forbid();

        var storageResolver = HttpContext.RequestServices.GetRequiredService<AlplaPortal.Application.Interfaces.Storage.IPersistentStoragePathResolver>();
        string storagePath;
        try
        {
            storagePath = storageResolver.ResolveFilePath(
                AlplaPortal.Application.Interfaces.Storage.PersistentStorageArea.Suppliers,
                doc.StoragePath);
        }
        catch (AlplaPortal.Application.Interfaces.Storage.PersistentStorageSecurityException)
        {
            return BadRequest("Referência de armazenamento inválida.");
        }
        if (!System.IO.File.Exists(storagePath)) return NotFound("Arquivo físico não encontrado.");

        var bytes = await System.IO.File.ReadAllBytesAsync(storagePath);
        return File(bytes, doc.ContentType ?? "application/octet-stream", doc.FileName);
    }

    /// <summary>
    /// Delete (soft) a supplier document.
    /// </summary>
    [HttpDelete("suppliers/documents/{documentId}")]
    [Authorize(Roles = "System Administrator,Buyer,Finance,Contracts,Local Manager")]
    public async Task<IActionResult> DeleteSupplierDocument(Guid documentId)
    {
        var doc = await _context.SupplierDocuments.FirstOrDefaultAsync(d => d.Id == documentId && !d.IsDeleted);
        if (doc == null) return NotFound();

        // Phase 3D: deleting a compliance document is a distinct, more sensitive capability than upload
        // (a Buyer may add documents but never delete them).
        var delCaps = await ResolveSupplierCapabilitiesAsync(doc.SupplierId);
        if (!delCaps.CanDeleteDocuments) return Forbid();

        var actorId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
        doc.IsDeleted = true;
        doc.DeletedAtUtc = DateTime.UtcNow;
        doc.DeletedByUserId = actorId;

        var supplier = await _context.Suppliers.FindAsync(doc.SupplierId);
        if (supplier != null)
        {
            supplier.UpdatedAtUtc = DateTime.UtcNow;
            supplier.UpdatedByUserId = actorId.ToString();
        }

        await _context.SaveChangesAsync();
        return NoContent();
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  SUPPLIER APPROVAL WORKFLOW (Phase 2 — DAF/DG two-step)
    // ═══════════════════════════════════════════════════════════════════════════


    /// <summary>
    /// Get all suppliers pending approval (for Approval Center).
    /// </summary>
    [HttpGet("suppliers/pending-approval")]
    [Authorize(Roles = "System Administrator,Final Approver")]
    public async Task<IActionResult> GetPendingSupplierApprovals()
    {
        var suppliers = await _context.Suppliers
            .Include(s => s.Documents.Where(d => !d.IsDeleted))
            .Where(s => s.RegistrationStatus == "PENDING_APPROVAL")
            .OrderBy(s => s.SubmittedAtUtc)
            .ToListAsync();

        var submitterIds = suppliers.Select(s => s.SubmittedByUserId).Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
        var users = await _context.Users.Where(u => submitterIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName);

        var result = suppliers.Select(s =>
        {
            var comp = BuildCompletenessReport(s);
            var requiredDocs = new[] { "CONTRIBUINTE", "CERTIDAO_COMERCIAL", "DIARIO_REPUBLICA", "ALVARA" };
            var uploadedTypes = s.Documents.Select(d => d.DocumentType).Distinct().ToList();
            var missingDocs = requiredDocs.Where(dt => !uploadedTypes.Contains(dt)).ToList();
            var submitterName = s.SubmittedByUserId.HasValue && users.ContainsKey(s.SubmittedByUserId.Value) ? users[s.SubmittedByUserId.Value] : "—";

            return new
            {
                s.Id,
                s.Name,
                s.TaxId,
                s.PortalCode,
                s.RegistrationStatus,
                SubmittedByUserName = submitterName,
                s.SubmittedAtUtc,
                CompletionPercentage = comp.CompletionPercentage,
                MissingItems = comp.MissingItems,
                DocumentSummary = new { Total = requiredDocs.Length, Uploaded = requiredDocs.Length - missingDocs.Count, Missing = missingDocs },
                s.ContactName1,
                s.ContactEmail1,
                s.ContactPhone1,
                s.BankIban,
                s.PaymentTerms,
                s.PaymentMethod,
                s.Address,
                s.BankAccountNumber,
                s.BankSwift,
            };
        }).ToList();

        return Ok(new { pendingFichas = result });
    }

    /// <summary>
    /// Submit supplier for Final Approver approval. Validates completeness first.
    /// </summary>
    [HttpPost("suppliers/{id}/submit-approval")]
    [Authorize(Roles = "System Administrator,Buyer,Finance,Contracts,Local Manager")]
    public async Task<IActionResult> SubmitSupplierForApproval(int id)
    {
        var entity = await _context.Suppliers
            .Include(s => s.Documents.Where(d => !d.IsDeleted))
            .FirstOrDefaultAsync(s => s.Id == id);
        if (entity == null) return NotFound();

        var submitCaps = await ResolveSupplierCapabilitiesAsync(id);
        if (!submitCaps.CanSubmitForApproval) return Forbid();

        // Only DRAFT, PENDING_COMPLETION, or ADJUSTMENT_REQUESTED can submit
        var submittable = new[] { "DRAFT", "PENDING_COMPLETION", "ADJUSTMENT_REQUESTED" };
        if (!submittable.Contains(entity.RegistrationStatus))
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Transição Inválida",
                Detail = $"Não é possível submeter para aprovação a partir do estado '{entity.RegistrationStatus}'.",
                Status = 400
            });
        }

        // Validate completeness
        var completeness = BuildCompletenessReport(entity);
        if (!completeness.IsComplete)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Ficha Incompleta",
                Detail = $"Para submeter para aprovação, preencha: {string.Join(", ", completeness.MissingItems)}.",
                Status = 400
            });
        }

        // Resolve Final Approver (mapped to "Final Approver" role, stored as DG for DB compatibility)
        var finalApprover = await _context.UserRoleAssignments
            .Where(ura => ura.Role.RoleName == "Final Approver")
            .Select(ura => ura.User)
            .Where(u => u.IsActive)
            .FirstOrDefaultAsync();
        if (finalApprover == null)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Aprovador Final Não Encontrado",
                Detail = "Nenhum utilizador com o papel 'Final Approver' está ativo. Configure um aprovador antes de submeter.",
                Status = 400
            });
        }

        var actorId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
        var previousStatus = entity.RegistrationStatus;

        entity.RegistrationStatus = "PENDING_APPROVAL";
        // Auto-stamp DAF as internal system step (not a real DAF approval)
        entity.DafApproverId = actorId;
        entity.DafApprovedAtUtc = DateTime.UtcNow;
        // Assign Final Approver
        entity.DgApproverId = finalApprover.Id;
        entity.DgApprovedAtUtc = null;
        entity.SubmittedByUserId = actorId;
        entity.SubmittedAtUtc = DateTime.UtcNow;
        entity.AdjustmentComment = null;
        entity.UpdatedAtUtc = DateTime.UtcNow;
        entity.UpdatedByUserId = actorId.ToString();

        _context.SupplierStatusHistories.Add(new Domain.Entities.SupplierStatusHistory
        {
            SupplierId = entity.Id,
            EventType = Domain.Constants.SupplierConstants.HistoryEventTypes.SubmittedForApproval,
            FromStatusCode = previousStatus,
            ToStatusCode = "PENDING_APPROVAL",
            Comment = $"Submetido para aprovação. Aprovador Final: {finalApprover.FullName}.",
            OccurredAtUtc = DateTime.UtcNow,
            ActorUserId = actorId
        });

        await _context.SaveChangesAsync();

        return Ok(new
        {
            entity.Id,
            entity.RegistrationStatus,
            FinalApproverName = finalApprover.FullName,
            entity.SubmittedAtUtc
        });
    }

    /// <summary>
    /// DAF approves supplier registration (Stage 1).
    /// </summary>
    [HttpPost("suppliers/{id}/daf-approve")]
    [Authorize(Roles = "System Administrator,Area Approver")]
    public async Task<IActionResult> DafApproveSupplier(int id)
    {
        var entity = await _context.Suppliers.FindAsync(id);
        if (entity == null) return NotFound();

        if (entity.RegistrationStatus != "PENDING_APPROVAL")
            return BadRequest(new ProblemDetails { Title = "Estado Inválido", Detail = "O fornecedor não está pendente de aprovação.", Status = 400 });

        if (entity.DafApprovedAtUtc != null)
            return BadRequest(new ProblemDetails { Title = "Já Aprovado", Detail = "A aprovação DAF já foi registada.", Status = 400 });

        var actorId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);

        entity.DafApprovedAtUtc = DateTime.UtcNow;
        entity.UpdatedAtUtc = DateTime.UtcNow;
        entity.UpdatedByUserId = actorId.ToString();

        _context.SupplierStatusHistories.Add(new Domain.Entities.SupplierStatusHistory
        {
            SupplierId = entity.Id,
            EventType = Domain.Constants.SupplierConstants.HistoryEventTypes.DafApproved,
            FromStatusCode = "PENDING_APPROVAL",
            ToStatusCode = "PENDING_APPROVAL",
            Comment = "Aprovação DAF concedida.",
            OccurredAtUtc = DateTime.UtcNow,
            ActorUserId = actorId
        });

        // Check if DG also already approved (shouldn't happen normally, but handle gracefully)
        if (entity.DgApprovedAtUtc != null)
        {
            entity.RegistrationStatus = "ACTIVE";
            entity.IsActive = true;
            _context.SupplierStatusHistories.Add(new Domain.Entities.SupplierStatusHistory
            {
                SupplierId = entity.Id,
                EventType = Domain.Constants.SupplierConstants.HistoryEventTypes.Activated,
                FromStatusCode = "PENDING_APPROVAL",
                ToStatusCode = "ACTIVE",
                Comment = "Fornecedor ativado após aprovação DAF e DG.",
                OccurredAtUtc = DateTime.UtcNow,
                ActorUserId = actorId
            });
        }

        await _context.SaveChangesAsync();
        return Ok(new { entity.Id, entity.RegistrationStatus, entity.DafApprovedAtUtc });
    }

    /// <summary>
    /// DAF returns supplier for adjustment (Stage 1). Mandatory comment.
    /// </summary>
    [HttpPost("suppliers/{id}/daf-return")]
    [Authorize(Roles = "System Administrator,Area Approver")]
    public async Task<IActionResult> DafReturnSupplier(int id, [FromBody] SupplierApprovalCommentDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Comment))
            return BadRequest(new ProblemDetails { Title = "Comentário Obrigatório", Detail = "É necessário justificar o pedido de reajuste.", Status = 400 });

        var entity = await _context.Suppliers.FindAsync(id);
        if (entity == null) return NotFound();

        if (entity.RegistrationStatus != "PENDING_APPROVAL")
            return BadRequest(new ProblemDetails { Title = "Estado Inválido", Detail = "O fornecedor não está pendente de aprovação.", Status = 400 });

        var actorId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);

        entity.RegistrationStatus = "ADJUSTMENT_REQUESTED";
        entity.AdjustmentComment = dto.Comment;
        entity.DafApprovedAtUtc = null;
        entity.DgApprovedAtUtc = null;
        entity.UpdatedAtUtc = DateTime.UtcNow;
        entity.UpdatedByUserId = actorId.ToString();

        _context.SupplierStatusHistories.Add(new Domain.Entities.SupplierStatusHistory
        {
            SupplierId = entity.Id,
            EventType = Domain.Constants.SupplierConstants.HistoryEventTypes.AdjustmentRequested,
            FromStatusCode = "PENDING_APPROVAL",
            ToStatusCode = "ADJUSTMENT_REQUESTED",
            Comment = dto.Comment,
            OccurredAtUtc = DateTime.UtcNow,
            ActorUserId = actorId
        });

        await _context.SaveChangesAsync();
        return Ok(new { entity.Id, entity.RegistrationStatus, entity.AdjustmentComment });
    }

    /// <summary>
    /// DG approves supplier registration (Stage 2). If DAF already approved, activates supplier.
    /// </summary>
    [HttpPost("suppliers/{id}/dg-approve")]
    [Authorize(Roles = "System Administrator,Final Approver")]
    public async Task<IActionResult> DgApproveSupplier(int id)
    {
        var entity = await _context.Suppliers.FindAsync(id);
        if (entity == null) return NotFound();

        if (entity.RegistrationStatus != "PENDING_APPROVAL")
            return BadRequest(new ProblemDetails { Title = "Estado Inválido", Detail = "O fornecedor não está pendente de aprovação.", Status = 400 });

        if (entity.DgApprovedAtUtc != null)
            return BadRequest(new ProblemDetails { Title = "Já Aprovado", Detail = "A aprovação DG já foi registada.", Status = 400 });

        var actorId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);

        entity.DgApprovedAtUtc = DateTime.UtcNow;
        entity.UpdatedAtUtc = DateTime.UtcNow;
        entity.UpdatedByUserId = actorId.ToString();

        _context.SupplierStatusHistories.Add(new Domain.Entities.SupplierStatusHistory
        {
            SupplierId = entity.Id,
            EventType = Domain.Constants.SupplierConstants.HistoryEventTypes.DgApproved,
            FromStatusCode = "PENDING_APPROVAL",
            ToStatusCode = entity.DafApprovedAtUtc != null ? "ACTIVE" : "PENDING_APPROVAL",
            Comment = "Aprovação DG concedida.",
            OccurredAtUtc = DateTime.UtcNow,
            ActorUserId = actorId
        });

        // Both approved → activate
        if (entity.DafApprovedAtUtc != null)
        {
            entity.RegistrationStatus = "ACTIVE";
            entity.IsActive = true;
            _context.SupplierStatusHistories.Add(new Domain.Entities.SupplierStatusHistory
            {
                SupplierId = entity.Id,
                EventType = Domain.Constants.SupplierConstants.HistoryEventTypes.Activated,
                FromStatusCode = "PENDING_APPROVAL",
                ToStatusCode = "ACTIVE",
                Comment = "Fornecedor ativado após aprovação DAF e DG.",
                OccurredAtUtc = DateTime.UtcNow,
                ActorUserId = actorId
            });
        }

        await _context.SaveChangesAsync();
        return Ok(new { entity.Id, entity.RegistrationStatus, entity.DgApprovedAtUtc });
    }

    /// <summary>
    /// DG returns supplier for adjustment (Stage 2). Mandatory comment.
    /// </summary>
    [HttpPost("suppliers/{id}/dg-return")]
    [Authorize(Roles = "System Administrator,Final Approver")]
    public async Task<IActionResult> DgReturnSupplier(int id, [FromBody] SupplierApprovalCommentDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Comment))
            return BadRequest(new ProblemDetails { Title = "Comentário Obrigatório", Detail = "É necessário justificar o pedido de reajuste.", Status = 400 });

        var entity = await _context.Suppliers.FindAsync(id);
        if (entity == null) return NotFound();

        if (entity.RegistrationStatus != "PENDING_APPROVAL")
            return BadRequest(new ProblemDetails { Title = "Estado Inválido", Detail = "O fornecedor não está pendente de aprovação.", Status = 400 });

        var actorId = Guid.Parse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);

        entity.RegistrationStatus = "ADJUSTMENT_REQUESTED";
        entity.AdjustmentComment = dto.Comment;
        entity.DafApprovedAtUtc = null;
        entity.DgApprovedAtUtc = null;
        entity.UpdatedAtUtc = DateTime.UtcNow;
        entity.UpdatedByUserId = actorId.ToString();

        _context.SupplierStatusHistories.Add(new Domain.Entities.SupplierStatusHistory
        {
            SupplierId = entity.Id,
            EventType = Domain.Constants.SupplierConstants.HistoryEventTypes.AdjustmentRequested,
            FromStatusCode = "PENDING_APPROVAL",
            ToStatusCode = "ADJUSTMENT_REQUESTED",
            Comment = dto.Comment,
            OccurredAtUtc = DateTime.UtcNow,
            ActorUserId = actorId
        });

        await _context.SaveChangesAsync();
        return Ok(new { entity.Id, entity.RegistrationStatus, entity.AdjustmentComment });
    }

    /// <summary>
    /// Get supplier completeness report — shows mandatory field/document status.
    /// </summary>
    [HttpGet("suppliers/{id}/completeness")]
    [Authorize(Roles = "System Administrator,Buyer,Finance,Contracts,Local Manager,Area Approver,Final Approver")]
    public async Task<IActionResult> GetSupplierCompleteness(int id)
    {
        var entity = await _context.Suppliers
            .Include(s => s.Documents.Where(d => !d.IsDeleted))
            .FirstOrDefaultAsync(s => s.Id == id);
        if (entity == null) return NotFound();

        if (!await CanReadSupplierSecondaryAsync(id)) return Forbid();

        var report = BuildCompletenessReport(entity);
        return Ok(report);
    }

    /// <summary>
    /// Get supplier audit history timeline.
    /// </summary>
    [HttpGet("suppliers/{id}/history")]
    [Authorize(Roles = "System Administrator,Buyer,Finance,Contracts,Local Manager,Area Approver,Final Approver")]
    public async Task<IActionResult> GetSupplierHistory(int id)
    {
        var supplier = await _context.Suppliers.FindAsync(id);
        if (supplier == null) return NotFound();

        if (!await CanReadSupplierSecondaryAsync(id)) return Forbid();

        var history = await _context.SupplierStatusHistories
            .Where(h => h.SupplierId == id)
            .OrderByDescending(h => h.OccurredAtUtc)
            .Include(h => h.ActorUser)
            .Select(h => new
            {
                h.Id,
                h.EventType,
                h.FromStatusCode,
                h.ToStatusCode,
                h.Comment,
                h.OccurredAtUtc,
                h.ActorUserId,
                ActorName = h.ActorUser.FullName
            })
            .ToListAsync();

        return Ok(history);
    }

    /// <summary>
    /// Check supplier registration status — used by P.O./Contract flows for operational restrictions.
    /// Returns supplier status and whether the operation is allowed/warned/blocked.
    /// </summary>
    [HttpGet("suppliers/{id}/registration-check")]
    [Authorize]
    public async Task<IActionResult> CheckSupplierRegistration(int id, [FromQuery] string operation = "po")
    {
        var entity = await _context.Suppliers
            .Select(s => new { s.Id, s.Name, s.RegistrationStatus })
            .FirstOrDefaultAsync(s => s.Id == id);
        if (entity == null) return NotFound();

        var status = entity.RegistrationStatus;
        var result = operation.ToLowerInvariant() switch
        {
            "po" => status switch
            {
                "ACTIVE" => new { Allowed = true, Warning = false, Blocked = false, Message = "" },
                "PENDING_APPROVAL" => new { Allowed = true, Warning = true, Blocked = false, Message = $"O fornecedor \"{entity.Name}\" está pendente de aprovação. A P.O. poderá ser emitida, mas recomenda-se aguardar a aprovação." },
                _ => new { Allowed = false, Warning = false, Blocked = true, Message = $"O fornecedor \"{entity.Name}\" não está ativo (estado: {Domain.Constants.SupplierConstants.StatusLabels.GetValueOrDefault(status, status)}). Não é possível emitir P.O." }
            },
            "contract" => status switch
            {
                "ACTIVE" => new { Allowed = true, Warning = false, Blocked = false, Message = "" },
                _ => new { Allowed = false, Warning = false, Blocked = true, Message = $"Apenas fornecedores ativos podem ser associados a contratos. Estado atual: {Domain.Constants.SupplierConstants.StatusLabels.GetValueOrDefault(status, status)}." }
            },
            "payment" => status switch
            {
                "ACTIVE" => new { Allowed = true, Warning = false, Blocked = false, Message = "" },
                _ => new { Allowed = false, Warning = false, Blocked = true, Message = $"Apenas fornecedores ativos podem receber pagamentos. Estado atual: {Domain.Constants.SupplierConstants.StatusLabels.GetValueOrDefault(status, status)}." }
            },
            "winner" => status switch
            {
                "ACTIVE" => new { Allowed = true, Warning = false, Blocked = false, Message = "" },
                _ => new { Allowed = true, Warning = true, Blocked = false, Message = $"O fornecedor \"{entity.Name}\" não está ativo (estado: {Domain.Constants.SupplierConstants.StatusLabels.GetValueOrDefault(status, status)}). A emissão de P.O. e criação de contratos será restrita até a ativação." }
            },
            _ => new { Allowed = true, Warning = false, Blocked = false, Message = "" }
        };

        return Ok(new { entity.Id, entity.Name, entity.RegistrationStatus, result.Allowed, result.Warning, result.Blocked, result.Message });
    }

    /// <summary>
    /// Builds a completeness report for a supplier ficha.
    /// Checks mandatory fields and required documents (excluding Alvará which is optional).
    /// </summary>
    private SupplierCompletenessReport BuildCompletenessReport(Domain.Entities.Supplier s)
    {
        var checks = new List<(string Category, string Label, bool IsComplete)>
        {
            ("identification", "Denominação Social", !string.IsNullOrWhiteSpace(s.Name)),
            ("identification", "NIF / Contribuinte", !string.IsNullOrWhiteSpace(s.TaxId)),
            ("identification", "Morada", !string.IsNullOrWhiteSpace(s.Address)),
            ("contact", "Nome do Contacto Principal", !string.IsNullOrWhiteSpace(s.ContactName1)),
            ("contact", "Telefone ou E-mail do Contacto", !string.IsNullOrWhiteSpace(s.ContactPhone1) || !string.IsNullOrWhiteSpace(s.ContactEmail1)),
            ("banking", "Conta Bancária", !string.IsNullOrWhiteSpace(s.BankAccountNumber)),
            ("banking", "IBAN", !string.IsNullOrWhiteSpace(s.BankIban)),
            ("commercial", "Condições de Pagamento", !string.IsNullOrWhiteSpace(s.PaymentTerms)),
            ("commercial", "Forma de Pagamento", !string.IsNullOrWhiteSpace(s.PaymentMethod)),
        };

        var uploadedTypes = s.Documents?.Where(d => !d.IsDeleted).Select(d => d.DocumentType).Distinct().ToList() ?? new List<string>();
        foreach (var mandatoryDoc in Domain.Constants.SupplierConstants.MandatoryDocumentTypes)
        {
            var docLabel = mandatoryDoc switch
            {
                "CONTRIBUINTE" => "Documento: Contribuinte",
                "CERTIDAO_COMERCIAL" => "Documento: Certidão Comercial",
                "DIARIO_REPUBLICA" => "Documento: Diário da República",
                _ => $"Documento: {mandatoryDoc}"
            };
            checks.Add(("documents", docLabel, uploadedTypes.Contains(mandatoryDoc)));
        }

        var totalChecks = checks.Count;
        var completedChecks = checks.Count(c => c.IsComplete);
        var missingItems = checks.Where(c => !c.IsComplete).Select(c => c.Label).ToList();

        // Category-level completeness
        var categories = checks
            .GroupBy(c => c.Category)
            .Select(g => new SupplierCompletenessCategory
            {
                Category = g.Key,
                Label = g.Key switch
                {
                    "identification" => "Identificação",
                    "contact" => "Contacto Principal",
                    "banking" => "Dados Bancários",
                    "commercial" => "Condições Comerciais",
                    "documents" => "Documentos Obrigatórios",
                    _ => g.Key
                },
                TotalItems = g.Count(),
                CompletedItems = g.Count(c => c.IsComplete),
                IsComplete = g.All(c => c.IsComplete),
                MissingItems = g.Where(c => !c.IsComplete).Select(c => c.Label).ToList()
            })
            .ToList();

        // Alvará info (optional — not blocking)
        var hasAlvara = uploadedTypes.Contains("ALVARA");

        return new SupplierCompletenessReport
        {
            TotalChecks = totalChecks,
            CompletedChecks = completedChecks,
            CompletionPercentage = totalChecks > 0 ? (int)Math.Round(100.0 * completedChecks / totalChecks) : 0,
            IsComplete = missingItems.Count == 0,
            MissingItems = missingItems,
            Categories = categories,
            HasAlvara = hasAlvara,
            AlvaraNote = hasAlvara ? null : "Alvará não enviado. Recomendado se aplicável à atividade do fornecedor."
        };
    }

    /// <summary>
    /// Returns the 3 business priority options for line items.
    /// Static list — not stored in DB as it is a fixed classification.
    /// </summary>
    [HttpGet("item-priorities")]
    public IActionResult GetItemPriorities()
    {
        var priorities = new[]
        {
            new { Code = "HIGH",   Name = "Alta",  DisplayOrder = 1 },
            new { Code = "MEDIUM", Name = "Média", DisplayOrder = 2 },
            new { Code = "LOW",    Name = "Baixa", DisplayOrder = 3 }
        };
        return Ok(priorities);
    }

    /// <summary>
    /// Returns all active line item statuses.
    /// Read-only for requesters. Buyer-editable in future phases.
    /// </summary>
    [HttpGet("line-item-statuses")]
    public async Task<IActionResult> GetLineItemStatuses([FromQuery] bool includeInactive = false)
    {
        var query = _context.LineItemStatuses.AsQueryable();
        if (!includeInactive) query = query.Where(s => s.IsActive);

        var items = await query
            .OrderBy(s => s.DisplayOrder)
            .Select(s => new { s.Id, s.Code, s.Name, s.DisplayOrder, s.BadgeColor, s.IsActive })
            .ToListAsync();

        return Ok(items);
    }

    // Cost Centers
    [HttpGet("cost-centers")]
    public async Task<IActionResult> GetCostCenters([FromQuery] int? plantId, [FromQuery] int? companyId, [FromQuery] bool includeInactive = false)
    {
        var query = _context.CostCenters.AsQueryable();

        if (companyId.HasValue)
        {
            query = query.Where(c => c.Plant.CompanyId == companyId.Value);
        }

        if (plantId.HasValue)
        {
            query = query.Where(c => c.PlantId == plantId.Value);
        }

        if (!includeInactive)
        {
            query = query.Where(c => c.IsActive);
        }

        var items = await query
            .OrderBy(c => c.Name)
            .Select(c => new { c.Id, c.Code, c.Name, c.IsActive, c.PlantId, PlantName = c.Plant.Name, CompanyId = c.Plant.CompanyId })
            .ToListAsync();

        return Ok(items);
    }

    [HttpGet("cost-centers/search")]
    public async Task<IActionResult> SearchCostCenters([FromQuery] string? q, [FromQuery] int? plantId, [FromQuery] int take = 20)
    {
        var queryable = _context.CostCenters.Where(c => c.IsActive);

        if (plantId.HasValue)
        {
            queryable = queryable.Where(c => c.PlantId == plantId.Value);
        }

        if (!string.IsNullOrWhiteSpace(q) && q.Length >= 1)
        {
            var queryText = q.ToUpper();
            queryable = queryable.Where(c =>
                c.Code.Contains(queryText) ||
                c.Name.ToUpper().Contains(queryText)
            );
        }
        else
        {
            take = 5;
        }

        var results = await queryable
            .OrderBy(c => c.Name)
            .Take(take)
            .Select(c => new { c.Id, c.Code, c.Name, c.PlantId })
            .ToListAsync();

        return Ok(results);
    }

    [HttpPost("cost-centers")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> CreateCostCenter([FromBody] CreateLookupDto dto)
    {
        if (dto.CompanyId == 0) // CompanyId field reused as PlantId for CostCenters
        {
            return BadRequest(new ProblemDetails { Title = "Erro de Validação", Detail = "O campo Planta é obrigatório para Centros de Custo." });
        }

        var plant = await _context.Plants.FindAsync(dto.CompanyId);
        if (plant == null)
        {
            return BadRequest(new ProblemDetails { Title = "Erro de Validação", Detail = "Planta inválida." });
        }

        var entity = new Domain.Entities.CostCenter { Code = dto.Code?.ToUpper() ?? string.Empty, Name = dto.Name, PlantId = dto.CompanyId, IsActive = true };
        _context.CostCenters.Add(entity);
        
        try
        {
            await _context.SaveChangesAsync();
            return Created($"/api/v1/lookups/cost-centers/{entity.Id}", new { entity.Id, entity.Code, entity.Name, entity.PlantId, entity.IsActive });
        }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("IX_CostCenters_Code") == true)
        {
            return Conflict(new ProblemDetails 
            { 
                Title = "Regra de Negócio Violada", 
                Detail = $"O Centro de Custo com o código '{dto.Code}' já existe.", 
                Status = 409 
            });
        }
    }

    [HttpPut("cost-centers/{id}")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> UpdateCostCenter(int id, [FromBody] CreateLookupDto dto)
    {
        var entity = await _context.CostCenters.FindAsync(id);
        if (entity == null) return NotFound();

        // Historical Immutability Check
        if (await _context.RequestLineItems.AnyAsync(r => r.CostCenterId == id))
        {
            return Conflict(new ProblemDetails
            {
                Title = "Regra de Negócio Violada",
                Detail = "Este registro já está em uso por pedidos históricos e não pode ser alterado. Por favor, desative-o e crie um novo para preservar o histórico.",
                Status = 409
            });
        }

        if (dto.CompanyId != 0)
        {
            var plant = await _context.Plants.FindAsync(dto.CompanyId);
            if (plant == null) return BadRequest(new ProblemDetails { Title = "Erro de Validação", Detail = "Planta inválida." });
            entity.PlantId = dto.CompanyId;
        }

        entity.Code = dto.Code?.ToUpper() ?? string.Empty;
        entity.Name = dto.Name;

        try
        {
            await _context.SaveChangesAsync();
            return NoContent();
        }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("IX_CostCenters_Code") == true)
        {
            return Conflict(new ProblemDetails 
            { 
                Title = "Regra de Negócio Violada", 
                Detail = $"O Centro de Custo com o código '{dto.Code}' já existe.", 
                Status = 409 
            });
        }
    }

    [HttpPut("cost-centers/{id}/toggle-active")]
    [Authorize(Roles = "System Administrator")]
    public async Task<IActionResult> ToggleCostCenterActive(int id)
    {
        var entity = await _context.CostCenters.FindAsync(id);
        if (entity == null) return NotFound();
        
        entity.IsActive = !entity.IsActive;
        await _context.SaveChangesAsync();
        return NoContent();
    }

    // Roles
    [HttpGet("roles")]
    public async Task<IActionResult> GetRoles()
    {
        var items = await _context.Roles
            .OrderBy(r => r.RoleName)
            .Select(r => new { r.Id, r.RoleName })
            .ToListAsync();

        return Ok(items);
    }
}

public class CreateLookupDto
{
    public string? Code { get; set; }
    public string Name { get; set; } = string.Empty;
    public int CompanyId { get; set; } // Only used for Plants
    public Guid? FinalApproverUserId { get; set; } // Only used for Companies
    public string? TaxId { get; set; } // Only used for Companies (internal NIF)
}

public class CreateSupplierDto
{
    public string? PortalCode { get; set; }
    public string? PrimaveraCode { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? TaxId { get; set; }
}

/// <summary>
/// Contextual DRAFT supplier creation from the Payment OCR flow. Deliberately excludes administrative
/// fields (PortalCode, PrimaveraCode, RegistrationStatus, IsActive) — those are never client-settable here.
/// </summary>
public class CreateSupplierFromPaymentOcrDto
{
    public string? Name { get; set; }
    public string? TaxId { get; set; }
    public string? Address { get; set; }
    public string? ContactName { get; set; }
    public string? ContactEmail { get; set; }
    public string? ContactPhone { get; set; }

    /// <summary>Proceed despite a suspected (same-name/different-NIF) duplicate.</summary>
    public bool ConfirmCreateDespiteDuplicate { get; set; }

    /// <summary>Raw OCR-extracted values, recorded for audit/provenance.</summary>
    public string? ExtractedName { get; set; }
    public string? ExtractedTaxId { get; set; }

    /// <summary>Internal-company NIF that was extracted then dropped (audit — supplier created without NIF).</summary>
    public string? InternalCompanyTaxIdExtracted { get; set; }

    /// <summary>Id of the name-matched supplier the user explicitly declined before creating a no-NIF supplier (audit).</summary>
    public int? RejectedSuggestedSupplierId { get; set; }
}

public class CreateUnitDto : CreateLookupDto
{
    public bool AllowsDecimalQuantity { get; set; } = true;
}

public class CreateCurrencyDto
{
    public string Code { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
}

public class UpdateSupplierFichaDto
{
    public string? Name { get; set; }
    public string? TaxId { get; set; }
    public string? PrimaveraCode { get; set; }
    public string? Address { get; set; }

    public string? ContactName1 { get; set; }
    public string? ContactRole1 { get; set; }
    public string? ContactPhone1 { get; set; }
    public string? ContactEmail1 { get; set; }

    public string? ContactName2 { get; set; }
    public string? ContactRole2 { get; set; }
    public string? ContactPhone2 { get; set; }
    public string? ContactEmail2 { get; set; }

    public string? BankAccountNumber { get; set; }
    public string? BankIban { get; set; }
    public string? BankSwift { get; set; }

    public string? PaymentTerms { get; set; }
    public string? PaymentMethod { get; set; }

    public string? Notes { get; set; }
}

public class UpdateSupplierStatusDto
{
    public string NewStatus { get; set; } = string.Empty;
    public string? Comment { get; set; }
}

public class SupplierApprovalCommentDto
{
    public string Comment { get; set; } = string.Empty;
}

public class SupplierCompletenessReport
{
    public int TotalChecks { get; set; }
    public int CompletedChecks { get; set; }
    public int CompletionPercentage { get; set; }
    public bool IsComplete { get; set; }
    public List<string> MissingItems { get; set; } = new();
    public List<SupplierCompletenessCategory> Categories { get; set; } = new();
    public bool HasAlvara { get; set; }
    public string? AlvaraNote { get; set; }
}

public class SupplierCompletenessCategory
{
    public string Category { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public int TotalItems { get; set; }
    public int CompletedItems { get; set; }
    public bool IsComplete { get; set; }
    public List<string> MissingItems { get; set; } = new();
}
