import { useCallback, useEffect, useState, type FormEvent } from "react";
import { api, type AuditRecord } from "../../api/client";
import { ErrorSummary, Field, formatTime, messageFor, PageTitle } from "../../components/Form";
import { sv } from "../../i18n/sv";

const PAGE = 50;

function actor(r: AuditRecord): string {
  if (r.actorKind === "server_cli") return `Serverkommando (${r.technicalIdentity ?? "okänd"})`;
  if (r.actorKind === "anonymous") return "Ej inloggad";
  return r.actorUserName ?? r.actorUserId ?? r.actorKind;
}

function details(json: string | null): string {
  if (!json) return "";
  try {
    return Object.entries(JSON.parse(json) as Record<string, string>).map(([k, v]) => `${k}: ${v}`).join(", ");
  } catch {
    return "";
  }
}

export function AuditPage() {
  const [rows, setRows] = useState<AuditRecord[]>([]);
  const [operation, setOperation] = useState("");
  const [applied, setApplied] = useState("");
  const [more, setMore] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [loaded, setLoaded] = useState(false);

  const load = useCallback(async (filter: string, before?: string) => {
    setError(null);
    const params = new URLSearchParams({ limit: String(PAGE) });
    if (filter) params.set("operation", filter);
    if (before) params.set("before", before);
    try {
      const page = await api.get<AuditRecord[]>(`/api/v1/admin/audit?${params}`);
      setRows((prev) => (before ? [...prev, ...page] : page));
      setMore(page.length === PAGE);
    } catch (e) {
      setError(messageFor(e));
    } finally {
      setLoaded(true);
    }
  }, []);

  useEffect(() => {
    void load("");
  }, [load]);

  function onFilter(e: FormEvent) {
    e.preventDefault();
    setApplied(operation.trim());
    void load(operation.trim());
  }

  return (
    <>
      <PageTitle>{sv.admin.auditTitle}</PageTitle>
      <p className="hint">{sv.admin.auditIntro}</p>
      <form className="filter-bar" onSubmit={onFilter} role="search">
        <Field label={sv.admin.filterOperation} hint={sv.admin.filterHint} value={operation} maxLength={100}
          onChange={(e) => setOperation(e.target.value)} spellCheck={false} />
        <button type="submit">{sv.admin.filter}</button>
        {applied && <button type="button" className="link" onClick={() => { setOperation(""); setApplied(""); void load(""); }}>{sv.admin.clearFilter}</button>}
      </form>
      <ErrorSummary>{error}</ErrorSummary>
      {loaded && rows.length === 0 && !error && <p>{sv.admin.noEvents}</p>}
      {rows.length > 0 && (
        <div className="table-wrap">
          <table>
            <thead>
              <tr>
                <th scope="col">{sv.admin.time}</th>
                <th scope="col">{sv.admin.operation}</th>
                <th scope="col">{sv.admin.outcome}</th>
                <th scope="col">{sv.admin.actor}</th>
                <th scope="col">{sv.admin.resource}</th>
                <th scope="col">{sv.admin.details}</th>
              </tr>
            </thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.eventId}>
                  <td className="nowrap">{formatTime(r.occurredAt)}</td>
                  <td><code>{r.operation}</code></td>
                  <td><span className={`outcome outcome-${r.outcome}`}>{sv.admin.outcomes[r.outcome] ?? r.outcome}</span></td>
                  <td>{actor(r)}</td>
                  <td className="mono-small">{r.resourceType ? `${r.resourceType} ${r.resourceId ?? ""}` : "–"}</td>
                  <td className="mono-small">{details(r.details)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {more && (
        <button type="button" onClick={() => load(applied, rows[rows.length - 1]?.occurredAt)}>{sv.admin.loadMore}</button>
      )}
    </>
  );
}
