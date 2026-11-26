import { useState, type FormEvent } from "react";
import { useLocation, useNavigate } from "react-router";
import { api } from "../api/client";
import { ErrorSummary, Field, messageFor, Notice, PageTitle } from "../components/Form";
import { sv } from "../i18n/sv";

export function LoginPage() {
  const navigate = useNavigate();
  const notice = (useLocation().state as { notice?: string } | null)?.notice;
  const [userName, setUserName] = useState("");
  const [password, setPassword] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function onSubmit(e: FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const result = await api.post<{ next: "mfa" | "enroll" }>("/api/v1/auth/login", { userName, password });
      setPassword("");
      navigate(result.next === "enroll" ? "/login/enroll" : "/login/mfa", { replace: true });
    } catch (err) {
      setError(messageFor(err));
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="auth-page">
      <form className="auth-card" onSubmit={onSubmit} noValidate>
        <p className="brand">{sv.appName}</p>
        <PageTitle>{sv.login.title}</PageTitle>
        {notice && !error && <Notice>{notice}</Notice>}
        <ErrorSummary>{error}</ErrorSummary>
        <Field label={sv.login.userName} name="username" autoComplete="username" required value={userName}
          onChange={(e) => setUserName(e.target.value)} autoCapitalize="none" spellCheck={false} />
        <Field label={sv.login.password} name="password" type="password" autoComplete="current-password" required
          value={password} onChange={(e) => setPassword(e.target.value)} />
        <button type="submit" className="primary" disabled={busy || !userName || !password}>
          {busy ? sv.login.submitting : sv.login.submit}
        </button>
        <p className="hint">{sv.login.hint}</p>
      </form>
    </div>
  );
}
