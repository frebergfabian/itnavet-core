import { useEffect, useId, useRef, type InputHTMLAttributes, type ReactNode } from "react";
import { ApiError, NetworkError } from "../api/client";
import { format, sv } from "../i18n/sv";

interface FieldProps extends InputHTMLAttributes<HTMLInputElement> {
  label: string;
  hint?: string;
  error?: string;
}

/** Fält med synlig etikett, hjälptext och felmeddelande kopplade via aria-describedby. */
export function Field({ label, hint, error, id, ...input }: FieldProps) {
  const generated = useId();
  const fieldId = id ?? generated;
  const hintId = hint ? `${fieldId}-hint` : undefined;
  const errorId = error ? `${fieldId}-error` : undefined;
  return (
    <div className="field">
      <label htmlFor={fieldId}>{label}</label>
      {hint && <p id={hintId} className="hint">{hint}</p>}
      <input
        id={fieldId}
        aria-invalid={error ? true : undefined}
        aria-describedby={[hintId, errorId].filter(Boolean).join(" ") || undefined}
        {...input}
      />
      {error && <p id={errorId} className="field-error">{error}</p>}
    </div>
  );
}

/** Felruta som läses upp av skärmläsare när den visas. */
export function ErrorSummary({ children }: { children: ReactNode }) {
  if (!children) return null;
  return <div className="alert alert-error" role="alert">{children}</div>;
}

export function Notice({ children }: { children: ReactNode }) {
  return <div className="alert alert-info" role="status">{children}</div>;
}

export function messageFor(error: unknown): string {
  if (error instanceof NetworkError) return sv.connectionLost;
  if (error instanceof ApiError) {
    if (error.problem.status >= 500) return format(sv.unexpectedError, { ref: error.problem.correlationId ?? "–" });
    return error.problem.detail ?? error.problem.title ?? sv.unexpectedError;
  }
  return format(sv.unexpectedError, { ref: "–" });
}

/** Sidrubrik som tar fokus vid sidbyte så att skärmläsare och tangentbord börjar rätt. */
export function PageTitle({ children }: { children: ReactNode }) {
  const ref = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    ref.current?.focus();
  }, []);
  return <h1 ref={ref} tabIndex={-1}>{children}</h1>;
}

export function formatTime(iso: string): string {
  return new Intl.DateTimeFormat("sv-SE", { dateStyle: "short", timeStyle: "medium", timeZone: "Europe/Stockholm" }).format(new Date(iso));
}
