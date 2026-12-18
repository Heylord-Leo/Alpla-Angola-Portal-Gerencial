using AlplaPortal.Domain.Entities;
using AlplaPortal.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using AlplaPortal.Domain.Constants;
using System.IO;
using System.Text.RegularExpressions;
using AlplaPortal.Application.Interfaces.Storage;
using AlplaPortal.Application.Models.Configuration;
using AlplaPortal.Infrastructure.Services.Storage;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AlplaPortal.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/v1/attachments")]
public class AttachmentsController : BaseController
{
    private readonly IPersistentStoragePathResolver _storageResolver;
    private readonly string _storagePath;
    private readonly SecurityOptions _securityOptions;

    /// <summary>
    /// Group statuses eligible for a PAYMENT_SCHEDULE attachment upload, evaluated against the
    /// selected RequestPoGroup for QUOTATION requests that have PO groups. Shared by both the
    /// initial uploadability fallback and the group-linkage enforcement below the switch statement,
    /// so the rule is defined exactly once. Mirrors FinancePaymentEligibilityService's
    /// SchedulableGroupStatuses (PO_ISSUED, PAYMENT_REQUEST_SENT, ADVANCE_PAYMENT_REQUIRED) plus
    /// PAYMENT_SCHEDULED, which this same case's existing parent-level check already allows (a
    /// re-upload after scheduling). ADVANCE_PAYMENT_SCHEDULED is deliberately excluded — no
    /// existing rule supports it (ScheduleAdvancePayment only ever runs from
    /// ADVANCE_PAYMENT_REQUIRED, never re-schedules).
    /// </summary>
    private static readonly string[] PaymentScheduleEligibleGroupStatuses =
    {
        RequestConstants.Statuses.PoIssued,
        RequestConstants.Statuses.PaymentRequestSent,
        RequestConstants.Statuses.AdvancePaymentRequired,
        RequestConstants.Statuses.PaymentScheduled
    };

    /// <summary>
    /// Request statuses in which a PAYMENT_PROOF may be uploaded, judged on the request scalar (every
    /// request type; QUOTATION additionally has the group-status fallback below). This is the only
    /// place that owns the proof-upload lifecycle rule — the Finance PAY flow uploads the proof here
    /// first and then settles through finance/{id}/pay (STANDARD) or requests/{id}/b2p/confirm-advance
    /// (ADVANCE), both of which require an existing PAYMENT_PROOF of the same request.
    /// v2.245.12: ADVANCE_PAYMENT_SCHEDULED added. A PAYMENT-type request whose advance has been
    /// scheduled carries that scalar (RequestStatusCalculator priority 25); v2.245.11 made such
    /// requests visible and payable in Finance, but this list still refused the mandatory proof, so
    /// the dedicated confirm-advance flow could never receive its attachment (TEST lifecycle finding,
    /// REQ-12/08/2026-241). The QUOTATION fallback already accepted the status at group level.
    /// </summary>
    private static readonly string[] PaymentProofEligibleRequestStatuses =
    {
        RequestConstants.Statuses.PoIssued,
        RequestConstants.Statuses.PaymentScheduled,
        RequestConstants.Statuses.PaymentCompleted,
        RequestConstants.Statuses.InFollowup,
        RequestConstants.Statuses.AdvancePaymentRequired,
        RequestConstants.Statuses.AdvancePaymentScheduled,
        RequestConstants.Statuses.AdvancePaymentCompleted,
        RequestConstants.Statuses.WaitingSupplierDelivery
    };

    [ActivatorUtilitiesConstructor]
    public AttachmentsController(
        ApplicationDbContext context,
        IOptions<SecurityOptions> securityOptions,
        IPersistentStoragePathResolver storageResolver) : base(context)
    {
        _securityOptions = securityOptions.Value;
        _storageResolver = storageResolver;
        _storagePath = _storageResolver.GetRootPath(PersistentStorageArea.Attachments);
    }

    /// <summary>
    /// Backward-compatible constructor for existing unit tests that instantiate AttachmentsController
    /// directly with mocked IWebHostEnvironment and IConfiguration. DI always uses the primary constructor.
    /// All security and fail-closed resolver rules remain enforced.
    /// </summary>
    public AttachmentsController(
        ApplicationDbContext context,
        IWebHostEnvironment env,
        IOptions<SecurityOptions> securityOptions,
        Microsoft.Extensions.Configuration.IConfiguration configuration)
        : this(context, securityOptions, PersistentStoragePathResolver.CreateForLegacyUnitTests(env, configuration))
    {
        if (string.IsNullOrWhiteSpace(env.EnvironmentName)
            || string.Equals(env.EnvironmentName, "Development", StringComparison.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(_storagePath))
            {
                Directory.CreateDirectory(_storagePath);
            }
        }
    }

    /// <summary>
    /// v2.249.2 — the quotation-document window as the quotation write endpoints see it: the request scalar window
    /// (RequestWorkflowHelper.CanMutateQuotation) OR the item-level window (QuotationWindowPolicy via
    /// QuotationWindowEvaluator: released / never-quoted lines not held by an active/approved batch, batch-model
    /// requests only). v2.249.1 documented this gate for the PROFORMA / QUOTATION upload but the controller was not
    /// changed; this is the actual implementation. Request.Status must be loaded.
    /// </summary>
    public static async Task<bool> QuotationDocumentWindowOpenAsync(ApplicationDbContext context, Request request)
    {
        if (RequestWorkflowHelper.CanMutateQuotation(request.Status!.Code)) return true;
        var window = await AlplaPortal.Infrastructure.Services.Purchasing.QuotationWindowEvaluator.EvaluateAsync(
            context, request.Id, request.RequestType?.Code, request.Status!.Code, request.IsCancelled);
        return window.IsOpen;
    }

    [HttpPost("upload/{requestId}")]
    public async Task<IActionResult> Upload(Guid requestId, [FromForm] List<IFormFile> files, [FromForm] IFormFile? file, [FromForm] string typeCode, [FromForm] Guid? poGroupId = null)
    {
        // Scoped check: Ensure user can access this request
        var scopedQuery = await GetScopedRequestsQuery();
        var request = await scopedQuery
            .Include(r => r.Status)
            .Include(r => r.RequestType)
            .Include(r => r.PoGroups)
            .FirstOrDefaultAsync(r => r.Id == requestId);
        
        if (request == null) return NotFound("Pedido não encontrado ou sem permissão de acesso.");

        // Backward compatibility: check both 'files' list and single 'file' parameter
        var filesToProcess = new List<IFormFile>();
        if (files != null && files.Count > 0) 
        {
            filesToProcess.AddRange(files);
        }
        else if (file != null) 
        {
            filesToProcess.Add(file);
        }

        if (filesToProcess.Count == 0) return BadRequest("Nenhum arquivo enviado.");

        // 0. Security Validation: Whitelist and Size
        foreach (var f in filesToProcess)
        {
            var extension = Path.GetExtension(f.FileName).ToLowerInvariant();
            
            // a) Check Whitelist
            if (!_securityOptions.Upload.AllowedExtensions.Contains(extension))
            {
                return BadRequest($"Extensão de arquivo não permitida: {extension}. Tipos permitidos: {string.Join(", ", _securityOptions.Upload.AllowedExtensions)}");
            }

            // b) Check Blocklist (Second layer)
            if (_securityOptions.Upload.BlockedExtensions.Contains(extension))
            {
                return BadRequest("O ficheiro enviado contém uma extensão proibida por motivos de segurança.");
            }

            // c) Check Size
            if (f.Length > _securityOptions.Upload.MaxFileSizeBytes)
            {
                return BadRequest($"O ficheiro {f.FileName} excede o limite de tamanho permitido (máximo {(_securityOptions.Upload.MaxFileSizeBytes / (1024 * 1024))}MB).");
            }

            // d) Content-Type consistency (Basic signal)
            bool isTypeConsistent = CheckContentTypeConsistency(extension, f.ContentType);
            if (!isTypeConsistent)
            {
                 // We don't block yet to avoid false positives, but we log it as a warning
                 Console.WriteLine($"[SECURITY WARNING] Extension/Mime mismatch: {extension} vs {f.ContentType} for file {f.FileName}");
            }
        }

        // 1. Validation: Upload permission based on Status, Request Type and Attachment Type
        bool isUploadable = false;
        string detail = "Não é permitido carregar este tipo de documento no estágio atual do workflow.";
        string statusCode = request.Status!.Code;
        string typeCodeStr = typeCode;

        switch (typeCodeStr)
        {
            case AttachmentConstants.Types.Proforma:
                // v2.249.2 — scalar window OR item-level window (lines released to quotation / partial submission).
                isUploadable = await QuotationDocumentWindowOpenAsync(_context, request);
                detail = "O documento Proforma só pode ser carregado nos estágios de Rascunho, Reajuste ou Cotação, ou enquanto existirem itens pendentes de cotação.";
                break;
            case AttachmentConstants.Types.Quotation:
                // Quotation/orçamento documents follow the same window as the quotation flow itself.
                isUploadable = await QuotationDocumentWindowOpenAsync(_context, request);
                detail = "O documento de Cotação só pode ser carregado nos estágios de Rascunho, Reajuste ou Cotação, ou enquanto existirem itens pendentes de cotação.";
                break;
            case AttachmentConstants.Types.PurchaseOrder:
                isUploadable = new[] { "APPROVED", RequestConstants.Statuses.PoIssued, RequestConstants.Statuses.PaymentScheduled, RequestConstants.Statuses.PaymentCompleted, RequestConstants.Statuses.InFollowup, RequestConstants.Statuses.WaitingPoCorrection, RequestConstants.Statuses.PoPartiallyUploaded }.Contains(statusCode);
                // QUOTATION group-first: allow PO upload when the target group is WAITING_PO/WAITING_PO_CORRECTION
                if (!isUploadable && poGroupId.HasValue && request.RequestType?.Code == RequestConstants.Types.Quotation)
                {
                    var targetGroup = await _context.RequestPoGroups.FirstOrDefaultAsync(g => g.Id == poGroupId.Value && g.RequestId == requestId);
                    if (targetGroup != null && new[] { RequestConstants.PoGroupStatuses.WaitingPo, RequestConstants.PoGroupStatuses.WaitingPoCorrection }.Contains(targetGroup.Status))
                    {
                        isUploadable = true;
                    }
                }
                // Phase 1 P.O. cancellation (D4): a replacement P.O. document for lines whose previous ECF annulment is
                // not yet confirmed by Finance is refused here too (RegisterPo is the state writer and locks; this is
                // the defensive front door so the Buyer cannot even upload the file).
                if (isUploadable && poGroupId.HasValue && request.RequestType?.Code == RequestConstants.Types.Quotation)
                {
                    var prior = await new AlplaPortal.Infrastructure.Services.Purchasing.PriorEcfConfirmationGuard(_context).EvaluateForGroupAsync(poGroupId.Value, lockRows: false);
                    if (prior.Blocked)
                    {
                        var priorPd = new ProblemDetails { Title = "Registo de P.O bloqueado", Detail = prior.Message, Status = 409 };
                        priorPd.Extensions["code"] = PoGroupCancellationConstants.ErrorCodes.PriorEcfConfirmationPending;
                        priorPd.Extensions["cancellations"] = prior.Cancellations;
                        return Conflict(priorPd);
                    }
                }
                detail = "O documento P.O só pode ser carregado a partir do estágio de Aprovação ou quando devolvido para correção.";
                break;
            case AttachmentConstants.Types.PoCancellation:
                // Phase 1 P.O. cancellation: optional evidence of the external ECF annulment, attached to the group by the
                // responsible Buyer (or an administrator) — before, during or after the cancellation.
                isUploadable = poGroupId.HasValue && request.RequestType?.Code == RequestConstants.Types.Quotation
                    && (CurrentUserRoles.Contains(RoleConstants.Buyer) || CurrentUserRoles.Contains(RoleConstants.SystemAdministrator));
                detail = "A evidência de anulação da ECF só pode ser carregada por um comprador num grupo P.O de um pedido de cotação.";
                break;
            case AttachmentConstants.Types.PaymentSchedule:
                isUploadable = new[] { RequestConstants.Statuses.PoIssued, RequestConstants.Statuses.PaymentScheduled }.Contains(statusCode);
                // QUOTATION group-first: allow schedule-document upload when the target group is
                // itself in a schedulable/already-scheduled status — mirrors the PurchaseOrder/
                // PaymentProof fallback pattern above, since the parent's aggregated status alone
                // cannot reflect a specific sibling group's state in a multi-group request.
                if (!isUploadable && poGroupId.HasValue && request.RequestType?.Code == RequestConstants.Types.Quotation)
                {
                    var targetScheduleGroup = await _context.RequestPoGroups.FirstOrDefaultAsync(g => g.Id == poGroupId.Value && g.RequestId == requestId);
                    if (targetScheduleGroup != null && PaymentScheduleEligibleGroupStatuses.Contains(targetScheduleGroup.Status))
                    {
                        isUploadable = true;
                    }
                }
                detail = "O Cronograma de Pagamento deve ser carregado nos estágios de emissão de P.O ou agendamento.";
                break;
            case AttachmentConstants.Types.PaymentProof:
                // v2.229.3: WAITING_SUPPLIER_DELIVERY joins both sets as compatibility
                // preservation ONLY — a confirmed advance now lands there instead of parking in
                // ADVANCE_PAYMENT_COMPLETED, and the proof re-upload Finance already had after
                // confirmation must survive the handoff. Nothing broader was enabled.
                isUploadable = PaymentProofEligibleRequestStatuses.Contains(statusCode);
                // QUOTATION group-first: allow payment proof when the target group is in a finance-eligible status
                if (!isUploadable && poGroupId.HasValue && request.RequestType?.Code == RequestConstants.Types.Quotation)
                {
                    var targetPayGroup = await _context.RequestPoGroups.FirstOrDefaultAsync(g => g.Id == poGroupId.Value && g.RequestId == requestId);
                    var financeEligibleGroupStatuses = new[] { RequestConstants.Statuses.PoIssued, RequestConstants.Statuses.PaymentScheduled, RequestConstants.Statuses.PaymentCompleted, RequestConstants.Statuses.InFollowup, RequestConstants.Statuses.AdvancePaymentRequired, RequestConstants.Statuses.AdvancePaymentScheduled, RequestConstants.Statuses.AdvancePaymentCompleted, RequestConstants.Statuses.WaitingSupplierDelivery };
                    if (targetPayGroup != null && financeEligibleGroupStatuses.Contains(targetPayGroup.Status))
                    {
                        isUploadable = true;
                    }
                }
                if (isUploadable && (statusCode == RequestConstants.Statuses.AdvancePaymentCompleted || statusCode == RequestConstants.Statuses.WaitingSupplierDelivery) && !CurrentUserRoles.Contains(RoleConstants.Finance) && !CurrentUserRoles.Contains(RoleConstants.SystemAdministrator))
                {
                    isUploadable = false;
                    detail = "Apenas usuários do Financeiro podem carregar comprovativos após a conclusão do adiantamento.";
                    break;
                }
                detail = "O Comprovante de Pagamento deve ser carregado nos estágios de emissão de P.O, agendamento, adiantamento ou conclusão.";
                break;
            case RequestAttachment.TYPE_OPERATION_INVOICE:
                // Release 4 Phase 3B: the Final Invoice evidence rides the SAME window as the
                // invoice registration it exists for — post-approval, pre-completion, never in
                // WAITING_PO_CORRECTION (OperationInvoiceLifecyclePolicy, the one rulebook).
                // Roles mirror the OperationInvoicesController mutation guard.
                isUploadable = AlplaPortal.Domain.Services.OperationInvoiceLifecyclePolicy
                    .CanCreateInRequestStatus(statusCode);
                if (isUploadable &&
                    !CurrentUserRoles.Contains(RoleConstants.Finance) &&
                    !CurrentUserRoles.Contains(RoleConstants.Buyer) &&
                    !CurrentUserRoles.Contains(RoleConstants.SystemAdministrator))
                {
                    isUploadable = false;
                    detail = "Apenas o Financeiro e o Comprador podem carregar a Fatura Final.";
                    break;
                }
                detail = "A Fatura Final só pode ser carregada depois da aprovação do pedido e " +
                         "enquanto o pedido não estiver concluído, rejeitado ou cancelado.";
                break;
            case RequestAttachment.TYPE_FISCAL_RECEIPT:
                // Release 4 Phase 4B: the Recibo Fiscal is the terminal closing evidence. It rides
                // the same post-approval/pre-completion window as the completion lifecycle, and
                // only the roles that may BIND it to a group may store it (rules R5/R6). Binding
                // itself is the separate, audited FiscalReceiptsController step — this case only
                // stores the file. Never TYPE_RECEIPT: that legacy code stays untouched (rule R18).
                isUploadable = AlplaPortal.Domain.Services.OperationInvoiceLifecyclePolicy
                    .CanCreateInRequestStatus(statusCode);
                if (isUploadable &&
                    !CurrentUserRoles.Contains(RoleConstants.Finance) &&
                    !CurrentUserRoles.Contains(RoleConstants.SystemAdministrator))
                {
                    isUploadable = false;
                    detail = "Apenas o Financeiro pode carregar o Recibo Fiscal.";
                    break;
                }
                detail = "O Recibo Fiscal só pode ser carregado depois da aprovação do pedido e " +
                         "enquanto o pedido não estiver concluído, rejeitado ou cancelado.";
                break;
            case RequestAttachment.TYPE_RECEIVING_EVIDENCE:
                // v2.229.4: OPTIONAL operational receiving evidence. Window = the receiving
                // phase (the same stages ConfirmReceiving/item receiving accept); actors = the
                // operational receiving capability (Receiving confirms, Buyer may register item
                // receipts, SysAdmin) — deliberately NOT Finance-gated and never mandatory.
                isUploadable = new[]
                {
                    RequestConstants.Statuses.PaymentCompleted,
                    RequestConstants.Statuses.WaitingSupplierDelivery,
                    RequestConstants.Statuses.WaitingReceipt,
                    RequestConstants.Statuses.InFollowup
                }.Contains(statusCode);
                // QUOTATION group-first fallback: the parent aggregate of a multi-group request
                // may lag a specific group's receiving stage — mirror the PO/proof pattern.
                if (!isUploadable && poGroupId.HasValue && request.RequestType?.Code == RequestConstants.Types.Quotation)
                {
                    var evidenceGroup = await _context.RequestPoGroups.FirstOrDefaultAsync(g => g.Id == poGroupId.Value && g.RequestId == requestId);
                    var receivingEligibleGroupStatuses = new[]
                    {
                        RequestConstants.Statuses.PaymentCompleted,
                        RequestConstants.Statuses.WaitingSupplierDelivery,
                        RequestConstants.Statuses.WaitingReceipt,
                        RequestConstants.Statuses.InFollowup
                    };
                    if (evidenceGroup != null && receivingEligibleGroupStatuses.Contains(evidenceGroup.Status))
                    {
                        isUploadable = true;
                    }
                }
                if (isUploadable &&
                    !CurrentUserRoles.Contains(RoleConstants.Receiving) &&
                    !CurrentUserRoles.Contains(RoleConstants.Buyer) &&
                    !CurrentUserRoles.Contains(RoleConstants.SystemAdministrator))
                {
                    isUploadable = false;
                    detail = "Apenas o Recebimento, o Comprador ou o Administrador de Sistema podem carregar o comprovativo de recebimento.";
                    break;
                }
                detail = "O Comprovativo de Recebimento só pode ser carregado durante a fase de recebimento.";
                break;
            case AttachmentConstants.Types.Receipt:
                isUploadable = new[] { "WAITING_RECEIPT" }.Contains(statusCode);
                if (isUploadable && !CurrentUserRoles.Contains(RoleConstants.Finance) && !CurrentUserRoles.Contains(RoleConstants.SystemAdministrator))
                {
                    isUploadable = false;
                    detail = "Apenas usuários do Financeiro podem carregar o Recibo.";
                    break;
                }
                detail = "O Recibo só pode ser carregado no estágio de Aguardando Recibo.";
                break;
            default:
                // For any other types, only allow upload in editable stages
                isUploadable = new[] { RequestConstants.Statuses.Draft, RequestConstants.Statuses.AreaAdjustment, RequestConstants.Statuses.FinalAdjustment, RequestConstants.Statuses.WaitingQuotation }.Contains(statusCode);
                detail = "Este documento só pode ser carregado em estágios editáveis.";
                break;
        }

        if (!isUploadable)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Upload Bloqueado",
                Detail = detail,
                Status = 400
            });
        }

        // ── v2.245.12: a supplied group must belong to THIS request, for every request type. ──
        // The request itself was resolved through the caller's access scope above, so this only ever
        // compares against the caller's own request; a foreign group id (another request's group, or a
        // random id) fails closed here, before any file is stored or any row written, and the persisted
        // RequestPoGroupId below can never point outside the request. The QUOTATION-specific blocks
        // further down keep their own (now redundant) checks and messages unchanged.
        if (poGroupId.HasValue && (request.PoGroups == null || !request.PoGroups.Any(g => g.Id == poGroupId.Value)))
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Grupo P.O. Inválido",
                Detail = "O RequestPoGroupId informado não pertence a este pedido.",
                Status = 400
            });
        }

        // ── QUOTATION group-linkage enforcement for PO and PaymentProof ──
        // When a QUOTATION request has PO groups, PO/PaymentProof uploads MUST be linked to a valid group.
        // PAYMENT requests and legacy QUOTATION without groups preserve existing behavior.
        var isQuotationWithGroups = request.RequestType?.Code == RequestConstants.Types.Quotation
            && request.PoGroups != null && request.PoGroups.Any();

        if (isQuotationWithGroups && typeCodeStr == AttachmentConstants.Types.PurchaseOrder)
        {
            if (!poGroupId.HasValue)
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Grupo P.O. Obrigatório",
                    Detail = "Para pedidos do tipo Cotação com grupos de P.O., é obrigatório informar o RequestPoGroupId ao carregar a P.O.",
                    Status = 400
                });
            }
            var poGroup = request.PoGroups.FirstOrDefault(g => g.Id == poGroupId.Value);
            if (poGroup == null)
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Grupo P.O. Inválido",
                    Detail = "O RequestPoGroupId informado não pertence a este pedido.",
                    Status = 400
                });
            }
            var allowedPoGroupStatuses = new[] { RequestConstants.PoGroupStatuses.WaitingPo, RequestConstants.PoGroupStatuses.WaitingPoCorrection };
            if (!allowedPoGroupStatuses.Contains(poGroup.Status))
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Upload Bloqueado",
                    Detail = $"O Grupo P.O. não está em status que permita upload de P.O. Status atual: {poGroup.Status}. Status permitidos: {string.Join(", ", allowedPoGroupStatuses)}.",
                    Status = 400
                });
            }
        }

        if (isQuotationWithGroups && typeCodeStr == AttachmentConstants.Types.PaymentProof)
        {
            if (!poGroupId.HasValue)
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Grupo P.O. Obrigatório",
                    Detail = "Para pedidos do tipo Cotação com grupos de P.O., é obrigatório informar o RequestPoGroupId ao carregar o comprovante de pagamento.",
                    Status = 400
                });
            }
            var payGroup = request.PoGroups.FirstOrDefault(g => g.Id == poGroupId.Value);
            if (payGroup == null)
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Grupo P.O. Inválido",
                    Detail = "O RequestPoGroupId informado não pertence a este pedido.",
                    Status = 400
                });
            }
            var financeEligible = new[] { 
                RequestConstants.Statuses.PoIssued, 
                RequestConstants.Statuses.PaymentScheduled, 
                RequestConstants.Statuses.PaymentCompleted, 
                RequestConstants.Statuses.InFollowup, 
                RequestConstants.Statuses.AdvancePaymentRequired, 
                RequestConstants.Statuses.AdvancePaymentScheduled, 
                RequestConstants.Statuses.AdvancePaymentCompleted 
            };
            if (!financeEligible.Contains(payGroup.Status))
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Upload Bloqueado",
                    Detail = $"O Grupo P.O. não está em status que permita upload de comprovante de pagamento. Status atual: {payGroup.Status}.",
                    Status = 400
                });
            }
        }

        if (isQuotationWithGroups && typeCodeStr == AttachmentConstants.Types.PaymentSchedule)
        {
            if (!poGroupId.HasValue)
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Grupo P.O. Obrigatório",
                    Detail = "Para pedidos do tipo Cotação com grupos de P.O., é obrigatório informar o RequestPoGroupId ao carregar o cronograma de pagamento.",
                    Status = 400
                });
            }
            var scheduleGroup = request.PoGroups.FirstOrDefault(g => g.Id == poGroupId.Value);
            if (scheduleGroup == null)
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Grupo P.O. Inválido",
                    Detail = "O RequestPoGroupId informado não pertence a este pedido.",
                    Status = 400
                });
            }
            if (!PaymentScheduleEligibleGroupStatuses.Contains(scheduleGroup.Status))
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Upload Bloqueado",
                    Detail = $"O Grupo P.O. não está em status que permita upload de cronograma de pagamento. Status atual: {scheduleGroup.Status}. Status permitidos: {string.Join(", ", PaymentScheduleEligibleGroupStatuses)}.",
                    Status = 400
                });
            }
        }

        var actorId = CurrentUserId;
        var user = await _context.Users.FindAsync(actorId);
        if (user == null) return Unauthorized("Usuário não identificado.");

        var savedAttachments = new List<object>();

        foreach (var f in filesToProcess)
        {
            // 1. Generate local storage path (deterministic, fail-closed, overwrite-protected)
            var fileId = Guid.NewGuid();
            var extension = Path.GetExtension(f.FileName).ToLowerInvariant();
            var storageFileName = $"{fileId}{extension}"; // Guaranteed unique and extension-safe
            var filePath = _storageResolver.ResolveFilePath(PersistentStorageArea.Attachments, storageFileName);

            var fileHash = string.Empty;
            using (var stream = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await f.CopyToAsync(stream);
            }

            // Compute hash for anti-duplication
            using (var streamForHash = new FileStream(filePath, FileMode.Open, FileAccess.Read))
            using (var sha256 = SHA256.Create())
            {
                var hashBytes = await sha256.ComputeHashAsync(streamForHash);
                fileHash = BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
            }

            // v2.249.4 — a P.O. file that is byte-identical to a QUOTATION / PROFORMA document of this request is quotation
            // evidence, not a purchase order: refused at the front door (RegisterPo repeats the check). Nothing was saved to
            // the database yet; the physical copy is removed.
            if (typeCodeStr == AttachmentConstants.Types.PurchaseOrder && !string.IsNullOrEmpty(fileHash))
            {
                var quotationTwin = await _context.RequestAttachments.AsNoTracking()
                    .Where(a => a.RequestId == requestId && !a.IsDeleted && a.FileHash == fileHash
                                && (a.AttachmentTypeCode == AttachmentConstants.Types.Quotation || a.AttachmentTypeCode == AttachmentConstants.Types.Proforma))
                    .Select(a => new { a.FileName, a.AttachmentTypeCode })
                    .FirstOrDefaultAsync();
                if (quotationTwin != null)
                {
                    try { System.IO.File.Delete(filePath); } catch { /* best effort: the row was never written */ }
                    var pd = new ProblemDetails
                    {
                        Title = "Documento não é uma P.O.",
                        Detail = $"O ficheiro '{f.FileName}' é o mesmo documento de {(quotationTwin.AttachmentTypeCode == AttachmentConstants.Types.Proforma ? "proforma" : "cotação")} já registado neste pedido ('{quotationTwin.FileName}'). Uma cotação não pode ser carregada como Ordem de Compra.",
                        Status = 400
                    };
                    pd.Extensions["code"] = "DOCUMENT_IS_QUOTATION_EVIDENCE";
                    return BadRequest(pd);
                }
            }

            // Sanitized name for display/audit
            var sanitizedDisplayFileName = SanitizeFileName(f.FileName);

            // 2. Create Attachment record
            var attachment = new RequestAttachment
            {
                Id = fileId,
                RequestId = requestId,
                RequestPoGroupId = poGroupId,
                FileName = sanitizedDisplayFileName, // Audit-safe and display-safe
                FileExtension = extension,
                FileSizeMBytes = (decimal)f.Length / (1024 * 1024),
                StorageReference = storageFileName, // Physical link
                AttachmentTypeCode = typeCode,
                FileHash = fileHash,
                UploadedByUserId = actorId,
                UploadedAtUtc = DateTime.UtcNow,
                IsDeleted = false
            };

            _context.RequestAttachments.Add(attachment);
            savedAttachments.Add(new { id = attachment.Id, fileName = attachment.FileName });
        }

        // 3. Add Aggregated History Entry
        string typeLabel = typeCode;
        if (typeCode == AttachmentConstants.Types.Proforma) typeLabel = "Proforma";
        else if (typeCode == AttachmentConstants.Types.Quotation) typeLabel = "Cotação";
        else if (typeCode == AttachmentConstants.Types.PurchaseOrder) typeLabel = "P.O";
        else if (typeCode == AttachmentConstants.Types.PaymentSchedule) typeLabel = "Cronograma de Pagamento";
        else if (typeCode == AttachmentConstants.Types.PaymentProof) typeLabel = "Comprovante de Pagamento";
        else if (typeCode == AttachmentConstants.Types.Receipt) typeLabel = "Recibo";
        else if (typeCode == RequestAttachment.TYPE_OPERATION_INVOICE) typeLabel = "Fatura Final";
        else if (typeCode == RequestAttachment.TYPE_FISCAL_RECEIPT) typeLabel = "Recibo Fiscal";
        else if (typeCode == RequestAttachment.TYPE_RECEIVING_EVIDENCE) typeLabel = "Comprovativo de Recebimento";

        string comment = filesToProcess.Count == 1 
            ? $"Documento \"{filesToProcess[0].FileName}\" ({typeLabel}) adicionado ao pedido por {user.FullName}."
            : $"{filesToProcess.Count} documentos do tipo {typeLabel} adicionados ao pedido por {user.FullName}.";

        var history = new RequestStatusHistory
        {
            Id = Guid.NewGuid(),
            RequestId = requestId,
            ActorUserId = actorId,
            ActionTaken = "DOCUMENTO ADICIONADO",
            PreviousStatusId = request.StatusId,
            NewStatusId = request.StatusId,
            Comment = comment,
            CreatedAtUtc = DateTime.UtcNow
        };

        _context.RequestStatusHistories.Add(history);
        
        // 4. Update parent request modification metadata
        request.UpdatedAtUtc = DateTime.UtcNow;
        request.UpdatedByUserId = actorId;

        await _context.SaveChangesAsync();

        return Ok(savedAttachments);
    }

    [HttpGet("check-duplicate")]
    public async Task<IActionResult> CheckDuplicate([FromQuery] string hash)
    {
        if (string.IsNullOrWhiteSpace(hash)) return BadRequest();

        var scopedQuery = await GetScopedRequestsQuery();

        var attachment = await _context.RequestAttachments
            .Include(a => a.Request)
            .Include(a => a.UploadedByUser)
            .Where(a => a.FileHash == hash && !a.IsDeleted)
            .FirstOrDefaultAsync();

        if (attachment != null)
        {
            // v2.229.10 cross-request LEVEL 1: whether this hash is an ACTIVE source document of
            // a LIVE request — the same discrimination the persistence guard enforces, so the
            // wizard can hard-block (no override) exactly where creation would 409 anyway.
            // Attachment-only reuse, voided documents and CANCELLED/REJECTED requests stay on
            // the long-standing warn-and-decide path.
            var activeTwin = await Helpers.PaymentSourceDocumentFileTwins
                .FindActiveTwinAsync(_context, hash, excludeRequestId: null);

            // When an active twin exists, IT is the request that matters — the metadata (and the
            // access check that gates it) must describe the twin's request, not whichever
            // attachment row happened to match first.
            var subjectRequestId = activeTwin?.Request.Id ?? attachment.RequestId;
            bool hasAccess = await scopedQuery.AnyAsync(r => r.Id == subjectRequestId);

            if (!hasAccess)
            {
                // The binary duplicate is real, but the current user has no access to the
                // original request — confirm the duplicate (and the blocking classification,
                // which the frontend needs to refuse) without disclosing ANY identifying
                // metadata about a request/document/user they cannot see.
                return Ok(new { isDuplicate = true, isActiveSourceDocument = activeTwin != null });
            }

            return Ok(new {
                isDuplicate = true,
                isActiveSourceDocument = activeTwin != null,
                requestNumber = activeTwin?.Request.RequestNumber ?? attachment.Request.RequestNumber,
                requestId = subjectRequestId,
                uploadedBy = attachment.UploadedByUser?.FullName ?? "Usuário Desconhecido",
                createdAtUtc = attachment.UploadedAtUtc
            });
        }

        return Ok(new { isDuplicate = false });
    }

    [HttpGet("{id}/download")]
    public async Task<IActionResult> Download(Guid id)
    {
        var attachment = await _context.RequestAttachments.FirstOrDefaultAsync(a => a.Id == id && !a.IsDeleted);
        if (attachment == null) 
        {
            return NotFound();
        }

        // Optional Scoped Check for Download
        var scopedQuery = await GetScopedRequestsQuery();
        var hasAccess = await scopedQuery.AnyAsync(r => r.Id == attachment.RequestId);
        if (!hasAccess) 
        {
            return Forbid("Sem permissão para baixar este anexo.");
        }

        string filePath;
        try
        {
            filePath = _storageResolver.ResolveFilePath(PersistentStorageArea.Attachments, attachment.StorageReference);
        }
        catch (PersistentStorageSecurityException)
        {
            return BadRequest("Referência de armazenamento inválida.");
        }
        
        if (!System.IO.File.Exists(filePath)) 
        {
            return NotFound("Arquivo físico não encontrado.");
        }

        var bytes = await System.IO.File.ReadAllBytesAsync(filePath);
        return File(bytes, "application/octet-stream", attachment.FileName);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var attachment = await _context.RequestAttachments
            .Include(a => a.Request)
            .ThenInclude(r => r.Status)
            .FirstOrDefaultAsync(a => a.Id == id);

        if (attachment == null) return NotFound();

        // Scoped check
        var scopedQuery = await GetScopedRequestsQuery();
        var hasAccess = await scopedQuery.AnyAsync(r => r.Id == attachment.RequestId);
        if (!hasAccess) return Forbid("Sem permissão para remover este anexo.");

        // Constraint: Deletion is only allowed when the request is in a specific status for that attachment type
        bool isDeletable = false;
        string detail = "Não é permitido excluir este tipo de documento no estágio atual do workflow.";

        switch (attachment.AttachmentTypeCode)
        {
            case AttachmentConstants.Types.Proforma:
                // v2.249.2 — same window as the upload (scalar OR item-level).
                isDeletable = await QuotationDocumentWindowOpenAsync(_context, attachment.Request);
                detail = "O documento Proforma só pode ser removido nos estágios de Rascunho, Reajuste ou Cotação, ou enquanto existirem itens pendentes de cotação.";
                break;
            case AttachmentConstants.Types.Quotation:
                isDeletable = await QuotationDocumentWindowOpenAsync(_context, attachment.Request);
                detail = "O documento de Cotação só pode ser removido nos estágios de Rascunho, Reajuste ou Cotação, ou enquanto existirem itens pendentes de cotação.";
                break;
            case AttachmentConstants.Types.PurchaseOrder:
            {
                // Request-scalar path (legacy / single-group / ambiguous ownership).
                var poScalarOk = new[] { "APPROVED", RequestConstants.Statuses.WaitingPoCorrection }.Contains(attachment.Request.Status!.Code);
                // v2.242.0 group-scoped path: in a multi-group request the request scalar may be
                // PO_PARTIALLY_UPLOADED even though THIS PO's owning group was returned for correction.
                // Allow the delete when the owning group itself is WAITING_PO_CORRECTION — never for any
                // other group status, and legacy attachments with no group ownership fall back to the
                // request-scalar rule above.
                var poGroupOk = false;
                if (attachment.RequestPoGroupId.HasValue)
                {
                    var owningGroupStatus = await _context.RequestPoGroups
                        .Where(g => g.Id == attachment.RequestPoGroupId.Value)
                        .Select(g => g.Status)
                        .FirstOrDefaultAsync();
                    // v2.249.5 — a temporary, unregistered upload of a group still WAITING_PO (abandoned registration
                    // attempt) may be cleaned up too; registered evidence is refused below by PoEvidenceProtection,
                    // whatever the group status.
                    poGroupOk = owningGroupStatus == RequestConstants.PoGroupStatuses.WaitingPoCorrection
                             || owningGroupStatus == RequestConstants.PoGroupStatuses.WaitingPo;
                }
                isDeletable = poScalarOk || poGroupOk;
                detail = "O documento P.O só pode ser removido enquanto o pedido está no status Aprovado, ou enquanto o grupo P.O correspondente aguarda registo ou está devolvido para correção.";
                break;
            }
            case AttachmentConstants.Types.PaymentSchedule:
                isDeletable = new[] { RequestConstants.Statuses.PoIssued, RequestConstants.Statuses.PaymentScheduled }.Contains(attachment.Request.Status!.Code);
                detail = "O Cronograma de Pagamento só pode ser removido enquanto estiver em emissão de P.O ou agendamento.";
                break;
            case AttachmentConstants.Types.PaymentProof:
                isDeletable = new[] { RequestConstants.Statuses.PoIssued, RequestConstants.Statuses.PaymentScheduled, RequestConstants.Statuses.PaymentCompleted, RequestConstants.Statuses.InFollowup }.Contains(attachment.Request.Status!.Code);
                detail = "O Comprovante de Pagamento só pode ser removido antes da finalização do pedido.";
                break;
            case AttachmentConstants.Types.Receipt:
                isDeletable = new[] { "WAITING_RECEIPT" }.Contains(attachment.Request.Status!.Code);
                if (isDeletable && !CurrentUserRoles.Contains(RoleConstants.Finance) && !CurrentUserRoles.Contains(RoleConstants.SystemAdministrator))
                {
                    isDeletable = false;
                    detail = "Apenas usuários do Financeiro podem remover o Recibo.";
                    break;
                }
                detail = "O Recibo só pode ser removido no estágio de Aguardando Recibo.";
                break;
            default:
                // For any other types, only allow deletion in editable stages
                isDeletable = new[] { RequestConstants.Statuses.Draft, RequestConstants.Statuses.AreaAdjustment, RequestConstants.Statuses.FinalAdjustment, RequestConstants.Statuses.WaitingQuotation }.Contains(attachment.Request.Status!.Code);
                detail = "Este documento só pode ser removido em estágios editáveis.";
                break;
        }

        if (!isDeletable)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Exclusão Bloqueada",
                Detail = detail,
                Status = 400
            });
        }

        // v2.249.2 — evidence protection (§7): a PROFORMA / QUOTATION document linked to a quotation that was EVER
        // submitted for approval (candidate or winner of any batch — active, approved, cancelled or released) stays
        // referenced by that approval evidence and is never removed, whatever the request/item window says.
        if (attachment.AttachmentTypeCode == AttachmentConstants.Types.Proforma || attachment.AttachmentTypeCode == AttachmentConstants.Types.Quotation)
        {
            var linked = await _context.Quotations.AsNoTracking().Include(q => q.Items)
                .Where(q => q.RequestId == attachment.RequestId && q.ProformaAttachmentId == attachment.Id)
                .ToListAsync();
            foreach (var q in linked)
            {
                var lockState = await AlplaPortal.Infrastructure.Services.Purchasing.QuotationSubmissionLock.EvaluateAsync(_context, q);
                if (lockState.IsSubmitted)
                {
                    var pd = new ProblemDetails
                    {
                        Title = "Documento de cotação submetida",
                        Detail = "Este documento pertence a uma cotação que já foi submetida para aprovação e faz parte da evidência do lote; não pode ser removido. " + lockState.Reason,
                        Status = 409
                    };
                    pd.Extensions["code"] = AlplaPortal.Infrastructure.Services.Purchasing.QuotationSubmissionLock.ReasonCode;
                    pd.Extensions["quotationId"] = q.Id;
                    return Conflict(pd);
                }
            }
        }

        // v2.249.5 — REGISTERED P.O. EVIDENCE IS NEVER DELETED (soft or hard). Found in TEST on REQ-628: the correction modal
        // offered "Remover P.O atual" while the group was WAITING_PO_CORRECTION and this endpoint soft-deleted the file
        // registered the day before (row kept with IsDeleted=1, bytes kept, but hidden from every list and from download).
        // Replacement is supersession by RegisterPo. Protected = voided, superseded, the group's current document, or
        // (legacy groups with no pointer) any registration of the owning group at/after the upload. Only a temporary,
        // never-registered upload (abandoned wizard attempt) remains deletable.
        // The decision and the write run in ONE transaction with the row locked (PoDocumentRowLock, SQL Server UPDLOCK/HOLDLOCK):
        // a register-po of this same file waits for this commit and then refuses (PO_DOCUMENT_CONCURRENT_CHANGE); a register-po
        // that committed first is seen here after the lock (pointer → 409). Returning early disposes the transaction → rollback.
        await using var evidenceTx = attachment.AttachmentTypeCode == AttachmentConstants.Types.PurchaseOrder && _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync()
            : null;
        if (attachment.AttachmentTypeCode == AttachmentConstants.Types.PurchaseOrder)
        {
            var stillThere = await AlplaPortal.Infrastructure.Services.Purchasing.PoDocumentRowLock.LockAndReloadAsync(_context, attachment);
            if (!stillThere || attachment.IsDeleted) return NoContent();   // already removed by a concurrent clean-up — idempotent, nothing written
            var protection = await EvaluatePoEvidenceProtectionAsync(_context, attachment);
            if (protection.IsProtected)
            {
                var pd = new ProblemDetails
                {
                    Title = "Evidência de P.O. protegida",
                    Detail = protection.Detail,
                    Status = 409
                };
                pd.Extensions["code"] = AlplaPortal.Domain.Services.PoEvidenceProtection.ErrorCode;
                pd.Extensions["reasonCode"] = protection.ReasonCode;
                return Conflict(pd);
            }
        }

        attachment.IsDeleted = true;

        // Record removal in history
        var actorId = CurrentUserId;
        var user = await _context.Users.FindAsync(actorId);
        if (user != null)
        {
            var history = new RequestStatusHistory
            {
                Id = Guid.NewGuid(),
                RequestId = attachment.RequestId,
                ActorUserId = actorId,
                ActionTaken = "DOCUMENTO REMOVIDO",
                PreviousStatusId = attachment.Request.StatusId,
                NewStatusId = attachment.Request.StatusId, // Preserve status
                Comment = $"Documento \"{attachment.FileName}\" ({attachment.AttachmentTypeCode}) removido do pedido por {user.FullName}.",
                CreatedAtUtc = DateTime.UtcNow
            };
            _context.RequestStatusHistories.Add(history);

            // Update parent request modification metadata to enable workflow progression
            attachment.Request.UpdatedAtUtc = DateTime.UtcNow;
            attachment.Request.UpdatedByUserId = actorId;
        }

        await _context.SaveChangesAsync();
        if (evidenceTx != null) await evidenceTx.CommitAsync();

        return NoContent();
    }

    /// <summary>
    /// v2.249.5 — loads the facts <see cref="AlplaPortal.Domain.Services.PoEvidenceProtection"/> needs for ONE P.O. file: the
    /// owning group's current pointer and the REGISTER_PO / REREGISTER_PO history rows of the request (group read from the
    /// history comment; rows naming no group count for every group). Same rule the details read model exposes (IsPoEvidence).
    /// </summary>
    internal static async Task<AlplaPortal.Domain.Services.PoEvidenceProtection.Verdict> EvaluatePoEvidenceProtectionAsync(ApplicationDbContext context, RequestAttachment attachment)
    {
        var groups = await context.RequestPoGroups.AsNoTracking()
            .Where(g => g.RequestId == attachment.RequestId)
            .Select(g => new { g.Id, g.CurrentPoAttachmentId })
            .ToListAsync();
        var groupIds = groups.Select(g => g.Id).ToList();
        Guid? pointer = attachment.RequestPoGroupId.HasValue
            ? groups.FirstOrDefault(g => g.Id == attachment.RequestPoGroupId.Value)?.CurrentPoAttachmentId
            : groups.Select(g => g.CurrentPoAttachmentId).FirstOrDefault(p => p == attachment.Id);
        var registrationActions = AlplaPortal.Domain.Services.PoEvidenceProtection.RegistrationActions;
        var rows = await context.RequestStatusHistories.AsNoTracking()
            .Where(h => h.RequestId == attachment.RequestId && registrationActions.Contains(h.ActionTaken))
            .Select(h => new { h.CreatedAtUtc, h.Comment })
            .ToListAsync();
        var registrations = rows.Select(h => new AlplaPortal.Domain.Services.PoEvidenceProtection.Registration(
            h.CreatedAtUtc, AlplaPortal.Domain.Services.PoEvidenceProtection.GroupFromHistoryComment(h.Comment, groupIds)));
        return AlplaPortal.Domain.Services.PoEvidenceProtection.Evaluate(
            new AlplaPortal.Domain.Services.PoEvidenceProtection.FileFacts(attachment.Id, attachment.RequestPoGroupId, attachment.UploadedAtUtc, attachment.VoidedAtUtc, attachment.SupersededAtUtc),
            pointer, registrations);
    }

    private string SanitizeFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return "unnamed_file";

        // 1. Get name and extension separatly to avoid messing with the dot
        string nameOnly = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);

        // 2. Remove any character that is not alphanumeric, space, hyphen or underscore
        // This prevents path traversal (../) and other malicious character injections in UI
        string sanitized = Regex.Replace(nameOnly, @"[^a-zA-Z0-9\s-_]", "");
        
        // 3. Replace spaces with underscores and trim
        sanitized = sanitized.Replace(" ", "_").Trim();

        if (string.IsNullOrEmpty(sanitized)) sanitized = "file";

        // 4. Truncate if too long (max 100 chars for DB safety)
        if (sanitized.Length > 100) sanitized = sanitized.Substring(0, 100);

        return sanitized + extension.ToLowerInvariant();
    }

    private bool CheckContentTypeConsistency(string extension, string contentType)
    {
        // Basic mapping of allowed extensions to expected MIME types
        // This is a "soft" check in Phase 1
        return extension switch
        {
            ".pdf" => contentType == "application/pdf",
            ".jpg" or ".jpeg" => contentType == "image/jpeg",
            ".png" => contentType == "image/png",
            ".docx" => contentType == "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".doc" => contentType == "application/msword",
            ".xlsx" => contentType == "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".xls" => contentType == "application/vnd.ms-excel",
            _ => true // Skip for others or if unknown
        };
    }
}
