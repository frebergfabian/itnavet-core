import { useState, type FormEvent } from "react";
import { Link, useNavigate } from "react-router";
import { api, ApiError, resetCsrf } from "../api/client";
import { useSession } from "../auth/session";
import { ErrorSummary, Field, messageFor, PageTitle } from "../components/Form";
import { format, sv } from "../i18n/sv";

export function MfaPage() {
  const navigate = useNavigate();
  const { refresh } = useSession();
  const [mode, setMode] = useState<"totp" | "recovery">("totp");
  const [code, setCode] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [expired, setExpired] = useState(false);
  const [busy, setBusy] = useState(false);

  async function onSubmit(e: FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      let notice: string | undefined;
      if (mode === "totp") {
        await api.post("/api/v1/auth/mfa", { code });
      } else {
        const result = await api.post<{ remainingRecoveryCodes: number }>("/api/v1/auth/recovery", { code });
        notice = format(sv.mfa.remaining, { n: result.remainingRecoveryCodes });
      }
      resetCsrf();
      await refresh();
      navigate("/profile", { replace: true, state: notice ? { notice } : undefined });
    } catch (err) {
      setCode("");
      setError(messageFor(err));
      if (err instanceof ApiError && err.problem.title?.includes("gått ut")) setExpired(true);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="auth-page">
      <form className="auth-card" onSubmit={onSubmit} noValidate>
        <p className="brand">{sv.appName}</p>
        <PageTitle>{sv.mfa.title}</PageTitle>
        <ErrorSummary>{error}</ErrorSummary>
        {expired ? (
          <Link to="/login" replace>{sv.mfa.restart}</Link>
        ) : (
          <>
            {mode === "totp" ? (
              <Field key="totp" label={sv.mfa.code} hint={sv.mfa.codeHint} name="code" inputMode="numeric"
                autoComplete="one-time-code" pattern="[0-9 ]*" maxLength={7} required autoFocus
                value={code} onChange={(e) => setCode(e.target.value)} />
            ) : (
              <Field key="recovery" label={sv.mfa.recoveryCode} hint={sv.mfa.recoveryHint} name="recovery"
                autoComplete="off" autoCapitalize="characters" spellCheck={false} maxLength={32} required autoFocus
                value={code} onChange={(e) => setCode(e.target.value)} />
            )}
            <button type="submit" className="primary" disabled={busy || !code}>
              {mode === "totp" ? sv.mfa.submit : sv.mfa.submitRecovery}
            </button>
            <button type="button" className="link" onClick={() => { setMode(mode === "totp" ? "recovery" : "totp"); setCode(""); setError(null); }}>
              {mode === "totp" ? sv.mfa.useRecovery : sv.mfa.useTotp}
            </button>
          </>
        )}
      </form>
    </div>
  );
}
