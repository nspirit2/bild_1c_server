using System.Data;
using System.Security.Cryptography;
using BuildSystem.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

internal static class AdminPasswordReset
{
    public static async Task<int> RunAsync(IServiceProvider services, string[] args)
    {
        if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]) || Console.IsInputRedirected)
        {
            Console.Error.WriteLine("Usage: reset-admin-password <email> (interactive console only).");
            return 2;
        }

        try
        {
            using var scope = services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<BuildSystemUser>>();
            var db = scope.ServiceProvider.GetRequiredService<BuildSystemDbContext>();
            var initial = await users.FindByEmailAsync(args[0]);
            if (initial is null || !await users.IsInRoleAsync(initial, "Administrator")) return Refused();
            var id = initial.Id;
            var stamp = initial.SecurityStamp;
            var password = ReadHidden("New password");
            if (password is null || password.Length == 0 || !string.Equals(password, ReadHidden("Confirm password"), StringComparison.Ordinal))
                return Refused();

            var strategy = db.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                await db.Database.ExecuteSqlRawAsync("DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource=N'BuildSystem:BootstrapAdmin', @LockMode=N'Exclusive', @LockOwner=N'Transaction', @LockTimeout=10000; IF @r < 0 THROW 51000, 'Admin maintenance lock unavailable', 1;");
                var user = await users.FindByEmailAsync(args[0]);
                if (user is null || user.Id != id || user.SecurityStamp != stamp || !await users.IsInRoleAsync(user, "Administrator"))
                    return Refused();
                var token = await users.GeneratePasswordResetTokenAsync(user);
                var result = await users.ResetPasswordAsync(user, token, password);
                if (!result.Succeeded)
                {
                    Console.Error.WriteLine("Password reset rejected: " + string.Join(", ", result.Errors.Select(e => e.Code)));
                    return 1;
                }
                user.AccessFailedCount = 0;
                user.LockoutEnd = null;
                // OS console operator, not an authenticated app user. TargetId identifies the affected account.
                db.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), ActorId = Guid.Empty, TargetId = id,
                    Action = "AdministratorPasswordResetFromConsole", CreatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
                await tx.CommitAsync();
                Console.WriteLine("Administrator password reset.");
                return 0;
            });
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Password reset unavailable or outcome unconfirmed. Verify sign-in before retrying.");
            return 1;
        }
    }

    private static int Refused()
    {
        Console.Error.WriteLine("Password reset refused: account changed, is not an administrator, or password confirmation did not match.");
        return 1;
    }

    private static string? ReadHidden(string prompt)
    {
        Console.Error.Write($"{prompt} (hidden, Esc to cancel): ");
        Span<char> buffer = stackalloc char[256];
        var length = 0;
        try
        {
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Escape) return null;
                if (key.Key == ConsoleKey.Enter) return new string(buffer[..length]);
                if (key.Key == ConsoleKey.Backspace) { if (length > 0) buffer[--length] = '\0'; }
                else if (!char.IsControl(key.KeyChar))
                {
                    if (length == buffer.Length) return null;
                    buffer[length++] = key.KeyChar;
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(buffer));
            Console.Error.WriteLine();
        }
    }
}
