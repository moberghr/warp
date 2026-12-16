// Frontend applications managed in the dashboard (§8.27) — mirrors Warp.Core.Models.ClientAppModels.

export interface ClientAppKey {
  id: number;
  /** The whole key: public by design, it ships in the browser bundle and can only write. */
  key: string;
  label: string | null;
  createdAt: string;
  createdBy: string;
  /** Null while the key is enabled. */
  disabledAt: string | null;
  disabledBy: string | null;
  /** To about a minute; null = never accepted. */
  lastUsedAt: string | null;
}

export interface ClientApp {
  id: number;
  name: string;
  allowedOrigins: string[];
  ingestUrl: string | null;
  createdAt: string;
  createdBy: string;
  keys: ClientAppKey[];
}

export interface ClientApps {
  apps: ClientApp[];
  /** Keys registered in code in the process that answered; read-only here. */
  codeKeys: { application: string; key: string }[];
  publicIngestUrl: string | null;
  /** The answering process's ingest path: something to suggest, never a fact. */
  suggestedIngestPath: string | null;
}

export interface ClientAppSettings {
  allowedOrigins: string[];
  ingestUrl: string | null;
}
