using BitSprint.Data;

namespace BitSprint.Components.Account;

public sealed class ConfirmationSendCooldown(TimeProvider clock)
{
    public const int CooldownSeconds = 60;
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(CooldownSeconds);
    private readonly Lock attemptLock = new();
    private readonly HashSet<string> reservedEmails = new(StringComparer.Ordinal);
    private readonly Queue<(string Email, long Timestamp)> attempts = new();

    // Call immediately before sending with the account that Identity saved or loaded.
    // A failed delivery still counts as an attempt.
    public bool TryBeginAttempt(ApplicationUser? user)
    {
        var normalizedEmail = user?.NormalizedEmail;
        if (user is null || user.EmailConfirmed || string.IsNullOrEmpty(normalizedEmail))
        {
            return false;
        }

        lock (attemptLock)
        {
            var now = clock.GetTimestamp();
            while (attempts.TryPeek(out var oldest)
                && clock.GetElapsedTime(oldest.Timestamp, now) >= Cooldown)
            {
                attempts.Dequeue();
                reservedEmails.Remove(oldest.Email);
            }

            if (!reservedEmails.Add(normalizedEmail))
            {
                return false;
            }

            attempts.Enqueue((normalizedEmail, now));
            return true;
        }
    }
}
