using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Services;
using StajEvrakSistemi.Web;

namespace StajEvrakSistemi.Controllers;

/// <summary>Yönetici: kullanıcı hesapları, kilit kaldırma ve öğrenci bilgilerini düzenleme.</summary>
[Authorize(Roles = RolePermissions.RoleAdmin)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class UsersController(StudentAccountService accounts) : Controller
{
    [HttpGet]
    public IActionResult Index() => View(accounts.GetAccounts(HttpContext.GetCurrentUser()));

    [HttpPost]
    public IActionResult Unlock(int id)
    {
        var admin = HttpContext.GetCurrentUser();
        try
        {
            var account = accounts.GetAccount(admin, id);
            accounts.Unlock(admin, id);
            TempData["UsersNotice"] = $"{account.FullName} hesabının kilidi kaldırıldı. Kullanıcı mevcut şifresiyle giriş yapabilir.";
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public IActionResult Edit(int id)
    {
        try
        {
            var account = accounts.GetAccount(HttpContext.GetCurrentUser(), id);
            return account.Role == UserRole.Student ? View(StudentProfileInput.From(account)) : NotFound();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    [HttpPost]
    public IActionResult Edit(int id, StudentProfileInput input)
    {
        var admin = HttpContext.GetCurrentUser();
        if (ModelState.IsValid)
        {
            try
            {
                accounts.UpdateStudent(admin, id, input.FullName, input.StudentNumber, input.Email, input.Phone);
                TempData["UsersNotice"] = $"{input.FullName.Trim()} bilgileri güncellendi.";
                return RedirectToAction(nameof(Index));
            }
            catch (KeyNotFoundException)
            {
                return NotFound();
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                ModelState.AddModelError(string.Empty, error.Message);
            }
        }

        var account = accounts.GetAccount(admin, id);
        input.Id = id;
        input.IdentityNumber = account.IdentityNumber;
        input.FailedLoginAttempts = account.FailedLoginAttempts;
        return View(input);
    }
}
