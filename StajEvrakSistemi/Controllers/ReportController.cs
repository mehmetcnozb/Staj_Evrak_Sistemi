using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Services;
using StajEvrakSistemi.Services.GoogleForms;
using StajEvrakSistemi.Models;
using StajEvrakSistemi.Web;

namespace StajEvrakSistemi.Controllers;

[Authorize(Roles = RolePermissions.RoleAdmin + "," + RolePermissions.RoleStudent)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class ReportController(AuthService auth, InternshipService internships, DocumentService documents,
    StatusWorkflowEngine workflow, Ek16MatcherService matcher, Ek16DocumentReader reader,
    GoogleFormTransferStore googleFormTransfers, GoogleFormCompletion googleFormCompletion, GoogleFormClient googleFormClient,
    TimeProvider clock, ILogger<ReportController> logger) : Controller
{
    [HttpGet]
    public IActionResult Details(int id) => View(BuildReport(id));

    [Authorize(Roles = RolePermissions.RoleAdmin), HttpPost]
    public IActionResult RetryGoogleForm([FromRoute] int id, long? transferId)
    {
        if (!ModelState.IsValid)
            return BadRequest();
        var user = HttpContext.GetCurrentUser();
        internships.GetApplication(user, id);
        try
        {
            if (googleFormClient.ConfigurationError is { } error)
                throw new InvalidOperationException(error);
            if (googleFormCompletion.QueueFromReport(user, id, transferId, clock.GetUtcNow()))
                TempData["ReportNotice"] = "Google Form aktarımı kuyruğa alındı.";
            else
                TempData["ReportError"] = "Bu aktarım mevcut durumda yeniden kuyruğa alınamıyor.";
        }
        catch (InvalidOperationException error)
        {
            TempData["ReportError"] = error.Message;
        }
        return RedirectToAction(nameof(Details), new { id });
    }

    [Authorize(Roles = RolePermissions.RoleAdmin), HttpGet]
    public IActionResult Download(int id)
    {
        var document = documents.GetDocuments(HttpContext.GetCurrentUser(), id).LastOrDefault();
        if (document is null || !System.IO.File.Exists(document.FilePath))
            return NotFound();

        return PhysicalFile(Path.GetFullPath(document.FilePath), "application/octet-stream",
            $"Ek-16-{document.Id}.{document.FileFormat}");
    }

    [Authorize(Roles = RolePermissions.RoleAdmin), HttpPost]
    public async Task<IActionResult> ReplaceDocument([FromRoute] int id, int documentId, IFormFile? file,
        CancellationToken cancellationToken)
    {
        var admin = HttpContext.GetCurrentUser();
        try
        {
            await Ek16Upload.Store(file, path => documents.ReplaceCompletedDocument(admin, id, documentId, path),
                logger, cancellationToken);
            TempData["ReportNotice"] = "Ek-16 değiştirildi. Yeni belge inceleme bekliyor.";
        }
        catch (DocumentValidationException error)
        {
            TempData["ReportError"] = string.Join(" ", error.Errors);
        }
        catch (InvalidOperationException error)
        {
            TempData["ReportError"] = error.Message;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "Ek-16 dosyası {ApplicationId} numaralı başvuru için değiştirilemedi.", id);
            TempData["ReportError"] = "Dosya kaydedilemedi. Lütfen tekrar deneyin.";
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    [Authorize(Roles = RolePermissions.RoleAdmin), HttpPost]
    public IActionResult DeleteDocument([FromRoute] int id, int documentId)
    {
        try
        {
            documents.DeleteDocument(HttpContext.GetCurrentUser(), documentId, completedApplicationId: id);
            TempData["ReportNotice"] = "Son Ek-16 belgesi silindi. Başvuru yeniden incelemeye açıldı.";
        }
        catch (InvalidOperationException error)
        {
            TempData["ReportError"] = error.Message;
        }
        return RedirectToAction(nameof(Details), new { id });
    }

    [Authorize(Roles = RolePermissions.RoleAdmin), HttpPost]
    public IActionResult Review([FromRoute] int id, ReviewInput review)
    {
        var report = BuildReport(id, review);
        if (report.Application.Status != ApplicationStatus.UnderReview)
            return Conflict();

        if (report.Document is null || report.Document.Id != review.DocumentId || report.ReadFields is null)
            return Conflict();

        if (ModelState.IsValid)
        {
            try
            {
                matcher.ReviewScannedDocument(HttpContext.GetCurrentUser(), id, review.DocumentId,
                    report.ReadFields, review.ToApprovalFields(), report.ReadError);
                TempData["ReportNotice"] = "Ek-16 inceleme sonucu kaydedildi.";
                return RedirectToAction(nameof(Details), new { id });
            }
            catch (InvalidOperationException error)
            {
                ModelState.AddModelError(string.Empty, error.Message);
            }
        }

        return View(nameof(Details), report);
    }

    [Authorize(Roles = RolePermissions.RoleAdmin), HttpPost]
    public IActionResult UpdateStatus([FromRoute] int id, ApplicationStatus? target, string? note)
    {
        if (!ModelState.IsValid || target is not (ApplicationStatus.UnderReview or ApplicationStatus.FaultyOrMissing
            or ApplicationStatus.Approved or ApplicationStatus.Completed) || note?.Length > 500)
            return BadRequest();

        var user = HttpContext.GetCurrentUser();
        try
        {
            if (target == ApplicationStatus.UnderReview && documents.GetDocuments(user, id).Count == 0)
                throw new InvalidOperationException("İncelemeyi başlatmak için Ek-16 belgesi yüklenmiş olmalıdır.");

            if (target == ApplicationStatus.Approved)
            {
                var report = BuildReport(id, includeReadingPreview: false);
                if (report.Document?.ApprovalReviewedAt is null || report.ReadFields is null)
                    throw new InvalidOperationException("Onaydan önce Ek-16 incelemesini kaydedin.");

                matcher.ReviewScannedDocument(user, id, report.Document.Id, report.ReadFields,
                    report.Document.ApprovalFields, report.ReadError);
                workflow.ApproveAndComplete(id, user);
            }
            else
                workflow.ChangeStatus(id, target.Value, user, note ?? "");

            TempData["ReportNotice"] = target == ApplicationStatus.Approved
                ? "Başvuru onaylandı ve Tamamlandı durumuna geçti."
                : "Başvuru durumu güncellendi.";
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            TempData["ReportError"] = error.Message;
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    public override void OnActionExecuted(ActionExecutedContext context)
    {
        switch (context.Exception)
        {
            case ForbiddenAccessException:
                context.Result = Forbid();
                context.ExceptionHandled = true;
                break;
            case KeyNotFoundException:
                context.Result = NotFound();
                context.ExceptionHandled = true;
                break;
        }
    }

    private ApplicationReport BuildReport(int id, ReviewInput? input = null, bool includeReadingPreview = true)
    {
        var user = HttpContext.GetCurrentUser();
        var application = internships.GetApplication(user, id);
        var document = documents.GetDocuments(user, id).LastOrDefault();
        var student = user.Role == UserRole.Student ? user : auth.GetUser(application.StudentId);
        var review = input ?? new ReviewInput
        {
            DocumentId = document?.Id ?? 0,
            StudentApprovalPresent = document?.ApprovalFields.StudentApprovalPresent,
            AdvisorApprovalPresent = document?.ApprovalFields.AdvisorApprovalPresent,
            EmployerFieldsComplete = document?.ApprovalFields.EmployerFieldsComplete,
            EmployerStampPresent = document?.ApprovalFields.EmployerStampPresent,
            EmployerSignaturePresent = document?.ApprovalFields.EmployerSignaturePresent
        };
        ScannedDocumentFields? fields = null;
        string? error = null;
        Ek16ReadingReport? reading = null;
        if (user.Role == UserRole.Admin && document is not null
            && (includeReadingPreview || application.Status == ApplicationStatus.UnderReview))
        {
            var documentReading = reader.ReadDetailed(document);
            (fields, error) = (documentReading.Fields, documentReading.Error);
            if (includeReadingPreview)
            {
                var comparison = matcher.PreviewDocumentComparison(user, id, document.Id, fields, error);
                reading = Ek16ReadingReport.Create(application, student as Student, fields, comparison, error, documentReading.Ocr);
            }
        }
        var showTransfer = user.Role == UserRole.Admin && application.Status == ApplicationStatus.Completed && document is not null
            && !string.IsNullOrWhiteSpace(application.GoogleFormUrl);
        var transfer = showTransfer ? googleFormTransfers.GetSummary(id, document!.Id) : null;
        var setupError = showTransfer && transfer?.Status != GoogleFormTransferStatus.Succeeded
            ? googleFormCompletion.GetMappingError(application.GoogleFormUrl) ?? googleFormClient.ConfigurationError : null;
        return new ApplicationReport(application, student?.FullName ?? "", document, workflow.GetHistory(id), review,
            fields, error, transfer, setupError, reading);
    }
}
