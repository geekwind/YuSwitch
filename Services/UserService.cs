using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using YuSwitch.Data;
using YuSwitch.Data.Entities;

namespace YuSwitch.Services;

public sealed class UserService
{
    private readonly IDbContextFactory<AppDbContext> _dbf;
    public UserService(IDbContextFactory<AppDbContext> dbf) => _dbf = dbf;

    public async Task<UserEntity> RegisterAsync(string email, string password, CancellationToken ct)
    {
        email = NormalizeEmail(email);
        if (!email.Contains('@') || email.Length > 320) throw new ArgumentException("valid email required");
        if (password.Length < 12 || password.Length > 256) throw new ArgumentException("password must be 12-256 characters");
        await using var db = await _dbf.CreateDbContextAsync(ct);
        if (await db.Users.AnyAsync(x => x.Email == email, ct)) throw new InvalidOperationException("email already registered");
        var user = new UserEntity { Email = email, Username = email[..email.IndexOf('@')], PasswordHash = HashPassword(password), Status = "active" };
        if (await db.Users.AnyAsync(x => x.Username == user.Username, ct)) user.Username += "_" + RandomNumberGenerator.GetInt32(1000, 9999);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        db.CreditLedger.Add(new CreditLedgerEntry { UserId = user.Id, AmountCents = 0, Kind = "signup", Reference = "local-signup", Note = "account created" });
        await db.SaveChangesAsync(ct);
        return user;
    }

    public async Task<(UserEntity User, string Token)?> LoginAsync(string email, string password, string? ip, CancellationToken ct)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var user = await db.Users.SingleOrDefaultAsync(x => x.Email == NormalizeEmail(email), ct);
        if (user is null || !user.Enabled || !VerifyPassword(password, user.PasswordHash)) return null;
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        db.UserSessions.Add(new UserSessionEntity { UserId = user.Id, TokenHash = HashToken(token), ExpiresAt = DateTime.UtcNow.AddDays(30), IpAddress = ip });
        await db.SaveChangesAsync(ct);
        return (user, token);
    }

    public async Task<UserEntity?> ResolveAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var s = await db.UserSessions.Include(x => x.User).SingleOrDefaultAsync(x => x.TokenHash == HashToken(token) && x.RevokedAt == null && x.ExpiresAt > now, ct);
        return s?.User is { Enabled: true } u ? u : null;
    }

    public async Task RevokeAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var s = await db.UserSessions.SingleOrDefaultAsync(x => x.TokenHash == HashToken(token), ct);
        if (s is not null) { s.RevokedAt = DateTime.UtcNow; await db.SaveChangesAsync(ct); }
    }

    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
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
