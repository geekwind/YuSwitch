using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using YuSwitch.Data;
using YuSwitch.Data.Entities;

namespace YuSwitch.Services;

public sealed class UserService
{
    public const int MinPasswordLength = 6;
    private readonly IDbContextFactory<AppDbContext> _dbf;
    private volatile int _hasActiveAdminCache = -1; // -1=unknown, 0=false, 1=true
    public UserService(IDbContextFactory<AppDbContext> dbf) => _dbf = dbf;

    public void InvalidateAdminCache() => _hasActiveAdminCache = -1;

    public async Task<bool> HasActiveAdminAsync(CancellationToken ct = default)
    {
        var cached = _hasActiveAdminCache;
        if (cached >= 0) return cached == 1;
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var has = await db.Users.AsNoTracking()
            .AnyAsync(u => u.Enabled && u.Status == "active" && u.Role == "admin", ct);
        _hasActiveAdminCache = has ? 1 : 0;
        return has;
    }

    public async Task<(UserEntity User, string? InitialPassword)> EnsureDefaultAdminAsync(
        string? passwordOverride = null, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var existingAdmin = await db.Users
            .FirstOrDefaultAsync(u => u.Role == "admin", ct);
        if (existingAdmin is not null)
        {
            _hasActiveAdminCache = existingAdmin.Enabled && existingAdmin.Status == "active" ? 1 : 0;
            return (existingAdmin, null);
        }

        // Promote existing 'admin' / 'admin@yuswitch.local' account if present before creating new.
        var candidate = await db.Users.FirstOrDefaultAsync(
            u => u.Username == "admin" || u.Email == "admin@yuswitch.local", ct);
        if (candidate is not null)
        {
            candidate.Role = "admin";
            candidate.Enabled = true;
            candidate.Status = "active";
            string? setPass = null;
            if (!string.IsNullOrWhiteSpace(passwordOverride))
            {
                candidate.PasswordHash = HashPassword(passwordOverride.Trim());
                setPass = passwordOverride.Trim();
            }
            candidate.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            _hasActiveAdminCache = 1;
            return (candidate, setPass);
        }

        var plainPassword = !string.IsNullOrWhiteSpace(passwordOverride)
            ? passwordOverride.Trim()
            : GenerateRandomPassword(14);
        var created = await CreateUserAsync(
            "admin@yuswitch.local", "admin", plainPassword,
            initialBalanceCents: 0, enabled: true, status: "active", ct: ct, role: "admin");
        return (created, plainPassword);
    }

    public async Task<UserEntity> RegisterAsync(string email, string password, CancellationToken ct) =>
        await CreateUserAsync(email, null, password, initialBalanceCents: 0, enabled: true, status: "active", ct);

    public Task<UserEntity> CreateUserAsync(
        string email, string? username, string password, long initialBalanceCents = 0,
        bool enabled = true, string status = "active", CancellationToken ct = default) =>
        CreateUserAsync(email, username, password, initialBalanceCents, enabled, status, ct, role: "user");

    public async Task<UserEntity> CreateUserAsync(
        string email, string? username, string password, long initialBalanceCents,
        bool enabled, string status, CancellationToken ct, string role)
    {
        email = NormalizeEmail(email);
        if (!email.Contains('@') || email.Length > 320) throw new ArgumentException("valid email required");
        if (password.Length < MinPasswordLength || password.Length > 256)
            throw new ArgumentException($"password must be {MinPasswordLength}-256 characters");
        if (initialBalanceCents < 0) throw new ArgumentException("initialBalanceCents must be >= 0");
        var normStatus = string.IsNullOrWhiteSpace(status) ? "active" : status.Trim().ToLowerInvariant();
        if (normStatus is not ("active" or "disabled" or "suspended"))
            throw new ArgumentException("status must be active, disabled, or suspended");
        var normRole = string.Equals(role?.Trim(), "admin", StringComparison.OrdinalIgnoreCase) ? "admin" : "user";

        await using var db = await _dbf.CreateDbContextAsync(ct);
        if (await db.Users.AnyAsync(x => x.Email == email, ct)) throw new InvalidOperationException("email already registered");

        var baseName = string.IsNullOrWhiteSpace(username) ? email[..email.IndexOf('@')] : username.Trim();
        if (baseName.Length == 0) baseName = "user";
        if (await db.Users.AnyAsync(x => x.Username == baseName, ct))
            baseName += "_" + RandomNumberGenerator.GetInt32(1000, 9999);

        var now = DateTime.UtcNow;
        var user = new UserEntity
        {
            Email = email,
            Username = baseName,
            PasswordHash = HashPassword(password),
            Balance = initialBalanceCents,
            Status = normStatus,
            Enabled = enabled,
            Role = normRole,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        db.CreditLedger.Add(new CreditLedgerEntry
        {
            UserId = user.Id,
            AmountCents = initialBalanceCents,
            Kind = initialBalanceCents > 0 ? "grant" : "signup",
            Reference = initialBalanceCents > 0 ? "admin-create" : "local-signup",
            Note = initialBalanceCents > 0 ? "account created with initial balance" : "account created",
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (normRole == "admin") _hasActiveAdminCache = -1;
        return user;
    }

    public async Task<(bool Ok, string Status, long Balance, CreditLedgerEntry? Entry)> AdjustBalanceAsync(
        int userId, long amountCents, string kind = "recharge", string? reference = null, string? note = null,
        CancellationToken ct = default, Guid? operationId = null)
    {
        if (amountCents == 0) return (false, "invalid_amount", 0, null);
        var normKind = string.IsNullOrWhiteSpace(kind) ? "recharge" : kind.Trim().ToLowerInvariant();
        if (normKind is not ("recharge" or "grant" or "adjustment" or "refund"))
            return (false, "invalid_kind", 0, null);
        var cleanRef = string.IsNullOrWhiteSpace(reference)
            ? "admin-" + (operationId ?? Guid.NewGuid()).ToString("N")[..12]
            : reference.Trim();
        var cleanNote = note?.Trim() ?? "";

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await _dbf.CreateDbContextAsync(ct);
                await using var tx = await db.Database.BeginTransactionAsync(ct);

                var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, ct);
                if (user is null) return (false, "not_found", 0, null);

                if (operationId is { } op)
                {
                    var prior = await db.CreditLedger.AsNoTracking()
                        .SingleOrDefaultAsync(e => e.UserId == userId && e.OperationId == op, ct);
                    if (prior is not null)
                    {
                        if (prior.AmountCents != amountCents || prior.Kind != normKind ||
                            prior.Reference != cleanRef || prior.Note != cleanNote)
                            return (false, "operation_conflict", user.Balance, null);
                        return (true, "ok", user.Balance, prior);
                    }
                }
                if (amountCents > 0 && user.Balance > long.MaxValue - amountCents)
                    return (false, "amount_overflow", user.Balance, null);

                var now = DateTime.UtcNow;
                var nowStr = now.ToString("O");
                var affected = await db.Database.ExecuteSqlAsync(
                    $"UPDATE Users SET Balance = Balance + {amountCents}, UpdatedAt = {nowStr} WHERE Id = {userId} AND Balance + {amountCents} >= 0",
                    ct);
                if (affected != 1)
                {
                    await tx.RollbackAsync(ct);
                    return (false, "insufficient_balance", user.Balance, null);
                }

                var entry = new CreditLedgerEntry
                {
                    UserId = userId,
                    OperationId = operationId,
                    AmountCents = amountCents,
                    Kind = normKind,
                    Reference = cleanRef,
                    Note = cleanNote,
                    CreatedAt = now,
                };
                db.CreditLedger.Add(entry);
                await db.SaveChangesAsync(ct);
                var updatedBalance = await db.Users.AsNoTracking()
                    .Where(x => x.Id == userId)
                    .Select(x => x.Balance)
                    .SingleAsync(ct);
                await tx.CommitAsync(ct);
                return (true, "ok", updatedBalance, entry);
            }
            catch (SqliteException ex) when (attempt < 5 && (ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6))
            {
                await Task.Delay(15 * (attempt + 1), ct);
            }
        }
    }

    public async Task<(UserEntity User, string Token)?> LoginAsync(string account, string password, string? ip, CancellationToken ct, bool adminSession = false)
    {
        if (string.IsNullOrWhiteSpace(account) || string.IsNullOrEmpty(password)) return null;
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var trimmed = account.Trim();
        var normEmail = NormalizeEmail(trimmed);
        var normPhone = NormalizePhone(trimmed);
        var user = await db.Users.SingleOrDefaultAsync(
            x => x.Email == normEmail
                 || x.Username == trimmed
                 || (normPhone != null && x.Phone == normPhone),
            ct);
        if (user is null || !user.Enabled || user.Status != "active" || !VerifyPassword(password, user.PasswordHash)) return null;
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        db.UserSessions.Add(new UserSessionEntity { UserId = user.Id, TokenHash = SessionHash(token, adminSession), ExpiresAt = DateTime.UtcNow.AddDays(30), IpAddress = ip });
        await db.SaveChangesAsync(ct);
        return (user, token);
    }

    public async Task<(UserEntity User, string Token, string PlainPassword)> QuickRegisterAsync(
        string machineUid, string? password, string? ip, CancellationToken ct)
    {
        var uid = machineUid?.Trim() ?? "";
        if (uid.Length < 8 || uid.Length > 128)
            throw new ArgumentException("machineUid must be 8-128 characters");

        var plainPassword = string.IsNullOrEmpty(password) ? GenerateRandomPassword(16) : password;
        if (plainPassword.Length < MinPasswordLength || plainPassword.Length > 256)
            throw new ArgumentException($"password must be {MinPasswordLength}-256 characters");

        await using var db = await _dbf.CreateDbContextAsync(ct);
        if (await db.Users.AnyAsync(x => x.MachineUid == uid, ct))
            throw new InvalidOperationException("device_already_registered");

        var slug = new string(uid.Where(char.IsLetterOrDigit).Take(8).ToArray()).ToLowerInvariant();
        if (slug.Length < 4) slug = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
        var synthEmail = $"dev_{slug}_{suffix}@device.local";
        while (await db.Users.AnyAsync(x => x.Email == synthEmail, ct))
        {
            suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
            synthEmail = $"dev_{slug}_{suffix}@device.local";
        }
        var username = $"user_{slug}_{suffix[..4]}";
        while (await db.Users.AnyAsync(x => x.Username == username, ct))
        {
            username = $"user_{slug}_{RandomNumberGenerator.GetInt32(1000, 9999)}";
        }

        var now = DateTime.UtcNow;
        var user = new UserEntity
        {
            Email = synthEmail,
            Username = username,
            PasswordHash = HashPassword(plainPassword),
            Balance = 0,
            Status = "active",
            Enabled = true,
            IsGuest = true,
            MachineUid = uid,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        db.CreditLedger.Add(new CreditLedgerEntry
        {
            UserId = user.Id,
            AmountCents = 0,
            Kind = "signup",
            Reference = "machine-uid-signup",
            Note = $"one-click device registration ({uid[..Math.Min(12, uid.Length)]})",
            CreatedAt = now,
        });
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        db.UserSessions.Add(new UserSessionEntity
        {
            UserId = user.Id,
            TokenHash = HashToken(token),
            ExpiresAt = now.AddDays(30),
            IpAddress = ip,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (user, token, plainPassword);
    }

    public async Task<UserEntity> BindContactAsync(
        int userId, string? email, string? phone, string? username, CancellationToken ct)
    {
        var hasEmail = !string.IsNullOrWhiteSpace(email);
        var hasPhone = !string.IsNullOrWhiteSpace(phone);
        var hasUsername = !string.IsNullOrWhiteSpace(username);
        if (!hasEmail && !hasPhone && !hasUsername)
            throw new ArgumentException("请至少填写要绑定的邮箱、手机号或用户名之一");

        await using var db = await _dbf.CreateDbContextAsync(ct);
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == userId, ct)
            ?? throw new KeyNotFoundException("user not found");

        if (hasEmail)
        {
            var normEmail = NormalizeEmail(email!);
            if (!normEmail.Contains('@') || normEmail.Length > 320)
                throw new ArgumentException("请输入合法的邮箱地址");
            if (await db.Users.AnyAsync(x => x.Id != userId && x.Email == normEmail, ct))
                throw new InvalidOperationException("该邮箱已被其他账号绑定");
            if (!string.Equals(user.Email, normEmail, StringComparison.Ordinal))
            {
                user.Email = normEmail;
                user.EmailVerified = false;
            }
            user.IsGuest = false;
        }

        if (hasPhone)
        {
            var normPhone = NormalizePhone(phone!)
                ?? throw new ArgumentException("请输入合法的手机号码（6-20 位数字或 + 区号）");
            if (await db.Users.AnyAsync(x => x.Id != userId && x.Phone == normPhone, ct))
                throw new InvalidOperationException("该手机号已被其他账号绑定");
            user.Phone = normPhone;
            user.IsGuest = false;
        }

        if (hasUsername)
        {
            var uname = username!.Trim();
            if (uname.Length < 2 || uname.Length > 64)
                throw new ArgumentException("用户名长度需在 2-64 个字符之间");
            if (await db.Users.AnyAsync(x => x.Id != userId && x.Username == uname, ct))
                throw new InvalidOperationException("用户名已被占用");
            user.Username = uname;
        }

        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return user;
    }

    public async Task ResetPasswordAsync(
        int userId, string? currentPassword, string newPassword, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < MinPasswordLength || newPassword.Length > 256)
            throw new ArgumentException($"password must be {MinPasswordLength}-256 characters");

        await using var db = await _dbf.CreateDbContextAsync(ct);
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == userId, ct)
            ?? throw new KeyNotFoundException("user not found");

        if (!string.IsNullOrEmpty(currentPassword) && !VerifyPassword(currentPassword, user.PasswordHash))
            throw new UnauthorizedAccessException("原密码不正确");

        user.PasswordHash = HashPassword(newPassword);
        user.IsGuest = false;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public static string? NormalizePhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        var trimmed = phone.Trim();
        var sb = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            if (char.IsDigit(ch)) sb.Append(ch);
            else if (ch == '+' && sb.Length == 0) sb.Append(ch);
            else if (ch is ' ' or '-' or '(' or ')') continue;
            else return null;
        }
        var res = sb.ToString();
        var digitCount = res.Count(char.IsDigit);
        return digitCount is >= 6 and <= 20 ? res : null;
    }

    public static string GenerateRandomPassword(int length = 16)
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var bytes = RandomNumberGenerator.GetBytes(length);
        var buf = new char[length];
        for (var i = 0; i < length; i++) buf[i] = chars[bytes[i] % chars.Length];
        return new string(buf);
    }

    public async Task<UserEntity?> ResolveAsync(string? token, CancellationToken ct, bool adminSession = false)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var s = await db.UserSessions.Include(x => x.User).SingleOrDefaultAsync(x => x.TokenHash == SessionHash(token, adminSession) && x.RevokedAt == null && x.ExpiresAt > now, ct);
        return s?.User is { Enabled: true, Status: "active" } u ? u : null;
    }

    public async Task RevokeAsync(string? token, CancellationToken ct, bool adminSession = false)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var s = await db.UserSessions.SingleOrDefaultAsync(x => x.TokenHash == SessionHash(token, adminSession), ct);
        if (s is not null) { s.RevokedAt = DateTime.UtcNow; await db.SaveChangesAsync(ct); }
    }

    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
    // Keep client sessions compatible. Legacy sessions cannot authorize the admin surface.
    private static string SessionHash(string token, bool adminSession) =>
        adminSession ? "admin:" + HashToken(token) : HashToken(token);

    public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 120_000, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256$120000${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }
    public static bool VerifyPassword(string password, string encoded)
    {
        var p = encoded.Split('$');
        if (p.Length != 4 || p[0] != "pbkdf2-sha256" || !int.TryParse(p[1], out var iterations)) return false;
        try { var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(p[2]), iterations, HashAlgorithmName.SHA256, 32); return CryptographicOperations.FixedTimeEquals(actual, Convert.FromBase64String(p[3])); } catch { return false; }
    }
}
