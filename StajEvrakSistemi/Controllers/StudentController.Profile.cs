using Microsoft.AspNetCore.Mvc;
using StajEvrakSistemi.Services;
using StajEvrakSistemi.Web;

namespace StajEvrakSistemi.Controllers;

public sealed partial class StudentController
{
    [HttpGet]
    public IActionResult Profile([FromServices] StudentAccountService accounts)
    {
        var student = HttpContext.GetCurrentUser();
        ViewData["Password"] = new PasswordChangeInput();
        return View(StudentProfileInput.From(accounts.GetAccount(student, student.Id)));
    }

    [HttpPost]
    public IActionResult Profile([FromServices] StudentAccountService accounts, StudentProfileInput input)
    {
        var student = HttpContext.GetCurrentUser();
        foreach (string detailError in StudentAccountService.DetailErrors(input.Department, input.Address, input.BirthDate))
            ModelState.AddModelError(string.Empty, detailError);
        if (ModelState.IsValid)
        {
            try
            {
                // Öğrenci numarası formdan gelse de yok sayılır; yalnızca yönetici değiştirebilir.
                accounts.UpdateStudent(student, student.Id, input.FullName, null, input.Email, input.Phone);
                accounts.SaveStudentDetails(student, student.Id, input.Department, input.Address, input.BirthDate);
                TempData["ProfileNotice"] = "Bilgileriniz güncellendi.";
                return RedirectToAction(nameof(Profile));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                ModelState.AddModelError(string.Empty, error.UserMessage());
            }
        }

        var account = accounts.GetAccount(student, student.Id);
        input.StudentNumber = account.StudentNumber;
        input.IdentityNumber = account.IdentityNumber;
        ViewData["Password"] = new PasswordChangeInput();
        return View(input);
    }

    [HttpPost]
    public IActionResult ChangePassword([FromServices] StudentAccountService accounts, PasswordChangeInput password)
    {
        var student = HttpContext.GetCurrentUser();
        if (!ModelState.IsValid)
        {
            TempData["ProfileError"] = string.Join(" ", ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
            return RedirectToAction(nameof(Profile));
        }
        try
        {
            accounts.ChangePassword(student, password.CurrentPassword, password.NewPassword);
            TempData["ProfileNotice"] = "Şifreniz değiştirildi.";
        }
        catch (ArgumentException error)
        {
            TempData["ProfileError"] = error.UserMessage();
        }
        return RedirectToAction(nameof(Profile));
    }
}
