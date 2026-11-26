import { useCallback, useEffect, useState } from "react";
import { api, type SystemStatus } from "../../api/client";
import { ErrorSummary, formatTime, messageFor, PageTitle } from "../../components/Form";
import { sv } from "../../i18n/sv";

function StatusText({ status }: { status: string }) {
  // Text bär statusen; färgen är bara ett komplement.
  return <span className={`status status-${status.toLowerCase()}`}>{sv.admin.statuses[status] ?? status}</span>;
}

export function StatusPage() {
  const [status, setStatus] = useState<SystemStatus | null>(null);
  const [error, setError] = useState<string | null>(null);

  const load = useCallback(async () => {
    setError(null);
    try {
      setStatus(await api.get<SystemStatus>("/api/v1/admin/system/status"));
    } catch (e) {
      setError(messageFor(e));
    }
  }, []);

  useEffect(() => {
    void load();
  }, [load]);

  return (
    <>
      <div className="page-head">
        <PageTitle>{sv.admin.statusTitle}</PageTitle>
        <button type="button" onClick={load}>{sv.admin.refresh}</button>
      </div>
      <ErrorSummary>{error}</ErrorSummary>
      {status && (
        <>
          <dl className="facts">
            <dt>{sv.admin.overall}</dt><dd><StatusText status={status.status} /></dd>
            <dt>{sv.admin.version}</dt><dd>{status.version}</dd>
            <dt>{sv.admin.environment}</dt><dd>{status.environment}</dd>
            <dt>{sv.admin.bootstrap}</dt><dd>{status.bootstrapCompleted ? sv.admin.yes : sv.admin.no}</dd>
            <dt>{sv.admin.checkedAt}</dt><dd>{formatTime(status.checkedAt)}</dd>
          </dl>
          <div className="table-wrap">
            <table>
              <thead>
                <tr><th scope="col">{sv.admin.check}</th><th scope="col">{sv.admin.result}</th><th scope="col">{sv.admin.description}</th></tr>
              </thead>
              <tbody>
                {status.checks.map((c) => (
                  <tr key={c.name}><td><code>{c.name}</code></td><td><StatusText status={c.status} /></td><td>{c.description ?? "–"}</td></tr>
                ))}
              </tbody>
            </table>
          </div>
        </>
      )}
    </>
  );
}
