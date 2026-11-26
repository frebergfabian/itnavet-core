import { StrictMode, type ReactNode } from "react";
import { createRoot } from "react-dom/client";
import { BrowserRouter, Navigate, Route, Routes } from "react-router";
import { SessionProvider, useSession } from "./auth/session";
import { AppShell } from "./components/AppShell";
import { sv } from "./i18n/sv";
import { AuditPage } from "./pages/admin/AuditPage";
import { StatusPage } from "./pages/admin/StatusPage";
import { EnrollPage } from "./pages/EnrollPage";
import { LoginPage } from "./pages/LoginPage";
import { MfaPage } from "./pages/MfaPage";
import { NotFoundPage } from "./pages/NotFoundPage";
import { ProfilePage } from "./pages/ProfilePage";
import "./styles.css";

function RequireSession({ children }: { children: ReactNode }) {
  const { me, loading } = useSession();
  if (loading) return <p className="loading" role="status">{sv.loading}</p>;
  if (!me) return <Navigate to="/login" replace />;
  return <>{children}</>;
}

/** Döljer sidor i gränssnittet. Servern kontrollerar samma rättighet vid varje anrop. */
function RequirePermission({ permission, children }: { permission: string; children: ReactNode }) {
  const { can } = useSession();
  return can(permission) ? <>{children}</> : <NotFoundPage />;
}

function AdminHome() {
  const { can } = useSession();
  return <Navigate to={can("core.system.status.read") ? "/admin/status" : "/admin/audit"} replace />;
}

function App() {
  return (
    <Routes>
      <Route path="/login" element={<LoginPage />} />
      <Route path="/login/mfa" element={<MfaPage />} />
      <Route path="/login/enroll" element={<EnrollPage />} />
      <Route element={<RequireSession><AppShell /></RequireSession>}>
        {/* Personlig dashboard och widgets tillkommer med Mina ärenden (leverans C/F). */}
        <Route index element={<Navigate to="/profile" replace />} />
        <Route path="/profile" element={<ProfilePage />} />
        <Route path="/admin" element={<RequirePermission permission="core.admin.access"><AdminHome /></RequirePermission>} />
        <Route path="/admin/status" element={<RequirePermission permission="core.system.status.read"><StatusPage /></RequirePermission>} />
        <Route path="/admin/audit" element={<RequirePermission permission="core.audit.read"><AuditPage /></RequirePermission>} />
        <Route path="*" element={<NotFoundPage />} />
      </Route>
    </Routes>
  );
}

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <BrowserRouter>
      <SessionProvider>
        <App />
      </SessionProvider>
    </BrowserRouter>
  </StrictMode>,
);
