import { NavLink, Outlet, useLocation, useNavigate } from "react-router";
import { useSession } from "../auth/session";
import { format, sv } from "../i18n/sv";
import { LogoutIcon, ShieldIcon, UserIcon } from "./Icons";

interface AppDef {
  key: string;
  name: string;
  /** Kort synlig etikett i ikonlisten. Det tillgängliga namnet (name) innehåller alltid den. */
  short: string;
  path: string;
  icon: () => React.JSX.Element;
  permission?: string;
  menu: { label: string; path: string; permission?: string }[];
}

// Appar utan åtkomst visas inte. Servern kontrollerar ändå varje anrop.
const apps: AppDef[] = [
  { key: "profile", name: sv.nav.profile, short: sv.nav.profileShort, path: "/profile", icon: UserIcon, menu: [{ label: sv.profile.title, path: "/profile" }] },
  {
    key: "admin",
    name: sv.nav.admin,
    short: sv.nav.adminShort,
    path: "/admin",
    icon: ShieldIcon,
    permission: "core.admin.access",
    menu: [
      { label: sv.nav.adminStatus, path: "/admin/status", permission: "core.system.status.read" },
      { label: sv.nav.adminAudit, path: "/admin/audit", permission: "core.audit.read" },
    ],
  },
];

export function AppShell() {
  const { me, can, logout } = useSession();
  const location = useLocation();
  const navigate = useNavigate();
  const visible = apps.filter((a) => !a.permission || can(a.permission));
  const current = visible.find((a) => location.pathname.startsWith(a.path));
  const menu = current?.menu.filter((m) => !m.permission || can(m.permission)) ?? [];

  async function onLogout() {
    await logout();
    navigate("/login", { replace: true });
  }

  return (
    <div className="shell">
      <a className="skip-link" href="#main">{sv.skipToContent}</a>
      <nav className="rail" aria-label={sv.nav.apps}>
        <span className="rail-logo" aria-hidden="true">IN</span>
        <ul>
          {visible.map((app) => (
            <li key={app.key}>
              <NavLink to={app.path} className="rail-item" aria-label={app.name} title={app.name}>
                <app.icon />
                <span className="rail-label">{app.short}</span>
              </NavLink>
            </li>
          ))}
        </ul>
        <button type="button" className="rail-item rail-logout" onClick={onLogout} aria-label={sv.nav.logout} title={sv.nav.logout}>
          <LogoutIcon />
          <span className="rail-label">{sv.nav.logout}</span>
        </button>
      </nav>
      {current && menu.length > 1 && (
        <nav className="sidemenu" aria-label={format(sv.nav.menu, { app: current.name })}>
          <p className="sidemenu-title">{current.name}</p>
          <ul>
            {menu.map((m) => (
              <li key={m.path}>
                <NavLink to={m.path} end>{m.label}</NavLink>
              </li>
            ))}
          </ul>
          <p className="sidemenu-user">{me?.displayName}</p>
        </nav>
      )}
      <main id="main" className="content">
        <Outlet />
      </main>
    </div>
  );
}
