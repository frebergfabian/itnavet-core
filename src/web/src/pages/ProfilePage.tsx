import { useCallback, useEffect, useState, type FormEvent } from "react";
import { useLocation, useNavigate } from "react-router";
import { api, ApiError, type SessionInfo } from "../api/client";
import { useSession } from "../auth/session";
import { ErrorSummary, Field, formatTime, messageFor, Notice, PageTitle } from "../components/Form";
import { format, sv } from "../i18n/sv";

function describeClient(ua: string | null): string {
  if (!ua) return "–";
  const browser = /Firefox\//.test(ua) ? "Firefox" : /Edg\//.test(ua) ? "Edge" : /Chrome\//.test(ua) ? "Chrome" : /Safari\//.test(ua) ? "Safari" : "Webbläsare";
  const os = /Windows/.test(ua) ? "Windows" : /Mac OS X/.test(ua) ? "macOS" : /Android/.test(ua) ? "Android" : /iPhone|iPad/.test(ua) ? "iOS" : /Linux/.test(ua) ? "Linux" : "";
  return os ? `${browser} på ${os}` : browser;
}

function describeMethod(methods: string): string {
  return methods.includes("recovery") ? "Lösenord + återställningskod" : "Lösenord + Authenticator";
}

export function ProfilePage() {
  const { me, clear } = useSession();
  const location = useLocation();
  const navigate = useNavigate();
  const notice = (location.state as { notice?: string } | null)?.notice;
  const [sessions, setSessions] = useState<SessionInfo[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  const load = useCallback(async () => {
    try {
      setSessions(await api.get<SessionInfo[]>("/api/v1/me/sessions"));
    } catch (e) {
      setError(messageFor(e));
    }
  }, []);

  useEffect(() => {
    void load();
  }, [load]);

  async function endSession(s: SessionInfo) {
    try {
      await api.delete(`/api/v1/me/sessions/${s.id}`);
      if (s.current) {
        clear();
        navigate("/login", { replace: true });
      } else {
        await load();
      }
    } catch (e) {
      setError(messageFor(e));
    }
  }

  if (!me) return null;

  return (
    <>
      <PageTitle>{sv.profile.title}</PageTitle>
      {notice && <Notice>{notice}</Notice>}
      <ErrorSummary>{error}</ErrorSummary>

      <section aria-labelledby="account-h">
        <h2 id="account-h">{sv.profile.account}</h2>
        <dl className="facts">
          <dt>{sv.profile.displayName}</dt><dd>{me.displayName}</dd>
          <dt>{sv.profile.userName}</dt><dd>{me.userName}</dd>
          <dt>{sv.profile.mfa}</dt><dd>{me.mfaEnabled ? sv.profile.mfaOn : "–"}</dd>
          <dt>{sv.profile.recoveryLeft}</dt><dd>{me.remainingRecoveryCodes}</dd>
        </dl>
      </section>

      <section aria-labelledby="sessions-h">
        <h2 id="sessions-h">{sv.profile.sessionsTitle}</h2>
        <p className="hint">{format(sv.profile.sessionsIntro, { idle: me.idleTimeoutMinutes })}</p>
        {sessions && (
          <div className="table-wrap">
            <table>
              <thead>
                <tr>
                  <th scope="col">{sv.profile.client}</th>
                  <th scope="col">{sv.profile.method}</th>
                  <th scope="col">{sv.profile.started}</th>
                  <th scope="col">{sv.profile.lastSeen}</th>
                  <th scope="col"><span className="visually-hidden">{sv.profile.end}</span></th>
                </tr>
              </thead>
              <tbody>
                {sessions.map((s) => (
                  <tr key={s.id}>
                    <td>
                      {describeClient(s.userAgent)}
                      {s.current && <span className="badge">{sv.profile.current}</span>}
                    </td>
                    <td>{describeMethod(s.authMethods)}</td>
                    <td>{formatTime(s.createdAt)}</td>
                    <td>{formatTime(s.lastSeenAt)}</td>
                    <td>
                      <button type="button" onClick={() => endSession(s)}
                        aria-label={format(sv.profile.endNamed, { client: describeClient(s.userAgent) })}>
                        {sv.profile.end}
                      </button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </section>

      <ChangePassword onChanged={() => { clear(); navigate("/login", { replace: true, state: { notice: sv.profile.passwordChanged } }); }} />
    </>
  );
}

function ChangePassword({ onChanged }: { onChanged: () => void }) {
  const [current, setCurrent] = useState("");
  const [next, setNext] = useState("");
  const [confirm, setConfirm] = useState("");
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function onSubmit(e: FormEvent) {
    e.preventDefault();
    const local: Record<string, string> = {};
    if (next.length < 12) local.newPassword = sv.profile.passwordTooShort;
    if (next !== confirm) local.confirm = sv.profile.passwordMismatch;
    setErrors(local);
    setError(null);
    if (Object.keys(local).length > 0) return;

    setBusy(true);
    try {
      await api.post("/api/v1/me/password", { currentPassword: current, newPassword: next });
      onChanged();
    } catch (err) {
      if (err instanceof ApiError && err.problem.errors) {
        setErrors(Object.fromEntries(Object.entries(err.problem.errors).map(([k, v]) => [k, v.join(" ")])));
      } else {
        setError(messageFor(err));
      }
    } finally {
      setBusy(false);
    }
  }

  return (
    <section aria-labelledby="password-h">
      <h2 id="password-h">{sv.profile.passwordTitle}</h2>
      <p className="hint">{sv.profile.passwordIntro}</p>
      <form onSubmit={onSubmit} noValidate className="narrow-form">
        <ErrorSummary>{error}</ErrorSummary>
        <Field label={sv.profile.currentPassword} type="password" autoComplete="current-password" value={current}
          onChange={(e) => setCurrent(e.target.value)} error={errors.currentPassword} />
        <Field label={sv.profile.newPassword} type="password" autoComplete="new-password" value={next}
          onChange={(e) => { setNext(e.target.value); setErrors((x) => ({ ...x, newPassword: "" })); }} error={errors.newPassword || undefined} />
        <Field label={sv.profile.confirmPassword} type="password" autoComplete="new-password" value={confirm}
          onChange={(e) => { setConfirm(e.target.value); setErrors((x) => ({ ...x, confirm: "" })); }} error={errors.confirm || undefined} />
        <button type="submit" disabled={busy || !current || !next || !confirm}>{sv.profile.changePassword}</button>
      </form>
    </section>
  );
}
