using ITNavet.Core.Sessions;

namespace ITNavet.UnitTests;

public class SessionRulesTests
{
    private static readonly DateTime Now = new(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SessionPolicyOptions Options = new();

    private static SessionSnapshot Session(
        TimeSpan? sinceLastSeen = null,
        TimeSpan? untilAbsolute = null,
        DateTime? revoked = null,
        bool active = true) =>
        new(Now - (sinceLastSeen ?? TimeSpan.FromMinutes(1)), Now + (untilAbsolute ?? TimeSpan.FromHours(1)), revoked, active, "stamp");

    [Fact]
    public void Defaults_follow_specification()
    {
        Assert.Equal(TimeSpan.FromMinutes(30), Options.IdleTimeout);
        Assert.Equal(TimeSpan.FromHours(8), Options.AbsoluteTimeout);
    }

    [Fact]
    public void Active_session_is_valid()
    {
        Assert.Equal(SessionState.Valid, SessionRules.Evaluate(Session(), "stamp", Now, Options));
    }

    [Fact]
    public void Missing_session_is_rejected()
    {
        Assert.Equal(SessionState.Missing, SessionRules.Evaluate(null, "stamp", Now, Options));
    }

    [Fact]
    public void Revoked_session_is_rejected()
    {
        Assert.Equal(SessionState.Revoked, SessionRules.Evaluate(Session(revoked: Now.AddMinutes(-1)), "stamp", Now, Options));
    }

    [Fact]
    public void Idle_session_expires_after_idle_timeout()
    {
        Assert.Equal(SessionState.Valid, SessionRules.Evaluate(Session(sinceLastSeen: TimeSpan.FromMinutes(29)), "stamp", Now, Options));
        Assert.Equal(SessionState.IdleExpired, SessionRules.Evaluate(Session(sinceLastSeen: TimeSpan.FromMinutes(30)), "stamp", Now, Options));
    }

    [Fact]
    public void Absolute_lifetime_wins_over_activity()
    {
        Assert.Equal(SessionState.AbsoluteExpired,
            SessionRules.Evaluate(Session(sinceLastSeen: TimeSpan.Zero, untilAbsolute: TimeSpan.Zero), "stamp", Now, Options));
    }

    [Fact]
    public void Changed_security_stamp_rejects_session()
    {
        Assert.Equal(SessionState.CredentialsChanged, SessionRules.Evaluate(Session(), "old-stamp", Now, Options));
        Assert.Equal(SessionState.CredentialsChanged, SessionRules.Evaluate(Session(), null, Now, Options));
    }

    [Fact]
    public void Inactive_user_rejects_session()
    {
        Assert.Equal(SessionState.UserInactive, SessionRules.Evaluate(Session(active: false), "stamp", Now, Options));
    }

    [Fact]
    public void Activity_is_written_at_most_once_per_interval()
    {
        Assert.False(SessionRules.ShouldRecordActivity(Now.AddSeconds(-30), Now, Options));
        Assert.True(SessionRules.ShouldRecordActivity(Now.AddSeconds(-60), Now, Options));
    }
}
