import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from "react";
import { api, ApiError, resetCsrf, setUnauthorizedHandler, type Me } from "../api/client";

interface SessionState {
  me: Me | null;
  loading: boolean;
  refresh: () => Promise<void>;
  logout: () => Promise<void>;
  clear: () => void;
  can: (permission: string) => boolean;
}

const SessionContext = createContext<SessionState | null>(null);

export function SessionProvider({ children }: { children: ReactNode }) {
  const [me, setMe] = useState<Me | null>(null);
  const [loading, setLoading] = useState(true);

  // Allt användarspecifikt tillstånd hålls i minnet och töms vid utloggning eller 401.
  const clear = useCallback(() => {
    setMe(null);
    resetCsrf();
  }, []);

  const refresh = useCallback(async () => {
    try {
      setMe(await api.get<Me>("/api/v1/me"));
    } catch (e) {
      if (e instanceof ApiError && e.problem.status === 401) clear();
      else throw e;
    } finally {
      setLoading(false);
    }
  }, [clear]);

  const logout = useCallback(async () => {
    try {
      await api.post("/api/v1/auth/logout");
    } finally {
      clear();
    }
  }, [clear]);

  useEffect(() => {
    setUnauthorizedHandler(clear);
    refresh().catch(() => setLoading(false));
  }, [clear, refresh]);

  const value = useMemo<SessionState>(
    () => ({ me, loading, refresh, logout, clear, can: (p) => me?.permissions.includes(p) ?? false }),
    [me, loading, refresh, logout, clear],
  );

  return <SessionContext.Provider value={value}>{children}</SessionContext.Provider>;
}

export function useSession(): SessionState {
  const ctx = useContext(SessionContext);
  if (!ctx) throw new Error("SessionProvider saknas");
  return ctx;
}
