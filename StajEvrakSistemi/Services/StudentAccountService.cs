using Microsoft.Data.Sqlite;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Data;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services;

/// <summary>Yönetici listesinde bir kullanıcı hesabı.</summary>
public sealed record UserAccountRow(int Id, UserRole Role, string FullName, string? StudentNumber,
    string IdentityNumber, string Email, string? Phone, int FailedLoginAttempts)
{
    public bool IsLocked => FailedLoginAttempts >= AuthService.MaxFailedAttempts;
}

/// <summary>
/// Hesap yönetimi: yöneticinin kilitli hesabı açması ve öğrenci bilgilerinin güncellenmesi.
/// Kimlik numarası değiştirilemez; hesabın ve veri seti eşleşmesinin dayanağıdır.
/// </summary>
public sealed class StudentAccountService(DatabaseManager database)
{
    public IReadOnlyList<UserAccountRow> GetAccounts(User admin)
    {
        EnsureAdmin(admin);
        using var connection = database.GetConnection();
        UserGuard.EnsureUserInDatabase(connection, null, admin);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Role, FullName, StudentNumber, IdentityNumber, Email, Phone, FailedLoginAttempts
            FROM Users ORDER BY CASE WHEN FailedLoginAttempts >= $max THEN 0 ELSE 1 END, Role DESC, FullName;
            """;
        command.Parameters.AddWithValue("$max", AuthService.MaxFailedAttempts);
        var rows = new List<UserAccountRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(new(reader.GetInt32(0), Enum.Parse<UserRole>(reader.GetString(1)), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt32(7)));
        return rows;
    }

    public UserAccountRow GetAccount(User actor, int userId)
    {
        if (actor.Role != UserRole.Admin && actor.Id != userId)
            throw new ForbiddenAccessException("403 Yetkisiz Erişim: Yalnızca kendi bilgilerinizi görebilirsiniz.");
        using var connection = database.GetConnection();
        UserGuard.EnsureUserInDatabase(connection, null, actor);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Role, FullName, StudentNumber, IdentityNumber, Email, Phone, FailedLoginAttempts
            FROM Users WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", userId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new KeyNotFoundException("Kullanıcı bulunamadı.");
        return new(reader.GetInt32(0), Enum.Parse<UserRole>(reader.GetString(1)), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt32(7));
    }

    /// <summary>Beş hatalı girişte kilitlenen hesabın deneme sayacını sıfırlar. Şifre değişmez.</summary>
    public void Unlock(User admin, int userId)
    {
        EnsureAdmin(admin);
        using var connection = database.GetConnection();
        UserGuard.EnsureUserInDatabase(connection, null, admin);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Users SET FailedLoginAttempts = 0 WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", userId);
        if (command.ExecuteNonQuery() == 0)
            throw new KeyNotFoundException("Kullanıcı bulunamadı.");
    }

    /// <summary>
    /// Öğrenci bilgilerini günceller. Öğrenci yalnızca kendi ad, e-posta ve telefonunu değiştirebilir;
    /// öğrenci numarasını yalnızca yönetici değiştirebilir. Ad veya öğrenci numarası değişirse
    /// tamamlanmamış başvuruların Ek-16 doğrulaması sıfırlanır; belge yeniden incelenmelidir.
    /// </summary>
    public void UpdateStudent(User actor, int studentId, string fullName, string? studentNumber, string email, string? phone)
    {
        bool isAdmin = actor.Role == UserRole.Admin && actor.HasPermission(Permission.ManageUsers);
        if (!isAdmin && actor.Id != studentId)
            throw new ForbiddenAccessException("403 Yetkisiz Erişim: Yalnızca kendi bilgilerinizi güncelleyebilirsiniz.");

        fullName = fullName?.Trim() ?? "";
        email = email?.Trim().ToLowerInvariant() ?? "";
        var errors = new List<string>();
        if (fullName.Length == 0 || fullName.Length > 120)
            errors.Add("Ad soyad boş olamaz.");
        if (!FormatValidator.IsValidEmail(email))
            errors.Add("Geçerli bir e-posta adresi girin.");
        string? normalizedPhone = null;
        if (!string.IsNullOrWhiteSpace(phone) && (normalizedPhone = FormatValidator.NormalizeTurkishPhone(phone)) is null)
            errors.Add("Geçerli bir Türkiye telefon numarası girin. Örnek: +90 555 123 45 67.");

        using var connection = database.GetConnection();
        using var transaction = connection.BeginTransaction();
        UserGuard.EnsureUserInDatabase(connection, transaction, actor);
        var current = Read(connection, transaction, studentId);
        if (current is null || current.Value.Role != UserRole.Student)
            throw new KeyNotFoundException("Öğrenci bulunamadı.");

        string newNumber = isAdmin && studentNumber is not null ? studentNumber.Trim() : current.Value.StudentNumber ?? "";
        if (!FormatValidator.IsValidStudentNumber(newNumber))
            errors.Add("Öğrenci numarası boş olamaz.");
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(" ", errors));

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE Users SET FullName = $name, StudentNumber = $number, Email = $email, Phone = $phone WHERE Id = $id;
                """;
            command.Parameters.AddWithValue("$name", fullName);
            command.Parameters.AddWithValue("$number", newNumber);
            command.Parameters.AddWithValue("$email", email);
            command.Parameters.AddWithValue("$phone", (object?)normalizedPhone ?? DBNull.Value);
            command.Parameters.AddWithValue("$id", studentId);
            try
            {
                command.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode is 2067 or 1555)
            {
                throw new InvalidOperationException("Bu e-posta veya öğrenci numarası başka bir hesapta kayıtlı.", ex);
            }
        }

        if (fullName != current.Value.FullName || newNumber != current.Value.StudentNumber)
            ResetVerifications(connection, transaction, studentId);
        transaction.Commit();
    }

    /// <summary>Öğrencinin kendi şifresini değiştirmesi; mevcut şifre doğrulanır.</summary>
    public void ChangePassword(User student, string currentPassword, string newPassword)
    {
        if (string.IsNullOrEmpty(newPassword))
            throw new ArgumentException("Yeni şifre boş olamaz.");
        using var connection = database.GetConnection();
        UserGuard.EnsureUserInDatabase(connection, null, student);
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT PasswordHash FROM Users WHERE Id = $id;";
        read.Parameters.AddWithValue("$id", student.Id);
        if (read.ExecuteScalar() is not string hash || !PasswordHasher.VerifyPassword(currentPassword ?? "", hash))
            throw new ArgumentException("Mevcut şifre hatalı.");
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Users SET PasswordHash = $hash WHERE Id = $id;";
        command.Parameters.AddWithValue("$hash", PasswordHasher.HashPassword(newPassword));
        command.Parameters.AddWithValue("$id", student.Id);
        command.ExecuteNonQuery();
    }

    private static (UserRole Role, string FullName, string? StudentNumber)? Read(
        SqliteConnection connection, SqliteTransaction transaction, int userId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Role, FullName, StudentNumber FROM Users WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", userId);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? (Enum.Parse<UserRole>(reader.GetString(0)), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2))
            : null;
    }

    // Öğrenci kimlik alanları değişince eski Ek-16 doğrulaması yeni bilgiler için geçerli değildir.
    private static void ResetVerifications(SqliteConnection connection, SqliteTransaction transaction, int studentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Documents SET IsApproved = 0, StudentFieldsVerified = 0, StudentFieldsVerifiedAt = NULL, VerifiedFieldsJson = NULL
                WHERE InternshipId IN (SELECT Id FROM Internships WHERE StudentId = $id AND Status <> 'Completed');
            UPDATE Internships SET Ek16Verified = 0, Ek16VerifiedAt = NULL WHERE StudentId = $id AND Status <> 'Completed';
            """;
        command.Parameters.AddWithValue("$id", studentId);
        command.ExecuteNonQuery();
    }

    private static void EnsureAdmin(User admin)
    {
        if (admin.Role != UserRole.Admin || !admin.HasPermission(Permission.ManageUsers))
            throw new ForbiddenAccessException("403 Yetkisiz Erişim: Bu işlemi yalnızca yönetici yapabilir.");
    }
}
