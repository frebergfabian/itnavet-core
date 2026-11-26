import { useEffect, useRef, useState, type FormEvent } from "react";
import { Link, useNavigate } from "react-router";
import { api, resetCsrf } from "../api/client";
import { useSession } from "../auth/session";
import { ErrorSummary, Field, messageFor, Notice, PageTitle } from "../components/Form";
import { sv } from "../i18n/sv";

interface Enrollment {
  sharedKey: string;
  qrCodeDataUri: string;
}

export function EnrollPage() {
  const navigate = useNavigate();
  const { refresh } = useSession();
  const [enrollment, setEnrollment] = useState<Enrollment | null>(null);
  const [codes, setCodes] = useState<string[] | null>(null);
  const [code, setCode] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);
  const [busy, setBusy] = useState(false);
  const started = useRef(false);

  useEffect(() => {
    // Starta registreringen en gång. Hemligheten finns bara i komponentens minne.
    if (started.current) return;
    started.current = true;
    api.post<Enrollment>("/api/v1/auth/enrollment").then(setEnrollment).catch((e) => setError(messageFor(e)));
  }, []);

  async function onSubmit(e: FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const result = await api.post<{ recoveryCodes: string[] }>("/api/v1/auth/enrollment/confirm", { code });
      setEnrollment(null);
      setCodes(result.recoveryCodes);
      resetCsrf();
    } catch (err) {
      setCode("");
      setError(messageFor(err));
    } finally {
      setBusy(false);
    }
  }

  async function done() {
    setCodes(null);
    await refresh();
    navigate("/", { replace: true });
  }

  async function copy() {
    if (!codes) return;
    await navigator.clipboard.writeText(codes.join("\n"));
    setCopied(true);
  }

  if (codes) {
    return (
      <div className="auth-page">
        <div className="auth-card">
          <PageTitle>{sv.enroll.recoveryTitle}</PageTitle>
          <p>{sv.enroll.recoveryIntro}</p>
          <ol className="recovery-codes">
            {codes.map((c) => <li key={c}><code>{c}</code></li>)}
          </ol>
          <button type="button" onClick={copy}>{sv.enroll.copy}</button>
          {copied && <Notice>{sv.enroll.copied}</Notice>}
          <button type="button" className="primary" onClick={done}>{sv.enroll.recoveryConfirm}</button>
        </div>
      </div>
    );
  }

  return (
    <div className="auth-page">
      <form className="auth-card" onSubmit={onSubmit} noValidate>
        <p className="brand">{sv.appName}</p>
        <PageTitle>{sv.enroll.title}</PageTitle>
        <ErrorSummary>{error}</ErrorSummary>
        {!enrollment && error && <Link to="/login" replace>{sv.mfa.restart}</Link>}
        {enrollment && (
          <>
            <p>{sv.enroll.intro}</p>
            <img className="qr" src={enrollment.qrCodeDataUri} alt={sv.enroll.qrAlt} width={220} height={220} />
            <p className="hint">{sv.enroll.manualKey}</p>
            <p><code className="shared-key">{enrollment.sharedKey}</code></p>
            <Field label={sv.enroll.code} name="code" inputMode="numeric" autoComplete="one-time-code" maxLength={7}
              required value={code} onChange={(e) => setCode(e.target.value)} />
            <button type="submit" className="primary" disabled={busy || !code}>{sv.enroll.submit}</button>
          </>
        )}
        {!enrollment && !error && <p>{sv.loading}</p>}
      </form>
    </div>
  );
}
