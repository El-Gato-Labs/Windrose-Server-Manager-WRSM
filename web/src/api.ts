type FetchImpl = typeof fetch;

const ANNOUNCEMENT_TIMEOUT_MS = 15000;
const LIVE_READ_TIMEOUT_MS = 8000;

export type WrsmHealth = {
  status: string;
  app: string;
  version: string;
  windrosePlus?: {
    status: string;
    version?: string;
  };
};

export type LoginResponse = {
  csrfToken: string;
};

export type Capability = {
  name: string;
  available: boolean;
  source: string;
  reason: string;
};

export type ManagedProcessKind = 'Game' | 'WindrosePlusDashboard' | number;
export type ManagedProcessState = 'Unknown' | 'Running' | 'Stopped' | 'Starting' | 'Stopping' | 'Failed' | number;
export type WatchdogMode = 'Enabled' | 'Disabled' | 'PausedByOperation' | number;
export type ServerOperationKind = 'None' | 'Start' | 'Stop' | 'Restart' | 'RestartWithUpdate' | 'UpdateWhileStopped' | number;
export type ServerOperationPhase =
  | 'Idle'
  | 'Queued'
  | 'Starting'
  | 'Stopping'
  | 'Updating'
  | 'StartingWindrosePlus'
  | 'StartingGame'
  | 'Completed'
  | 'Failed'
  | number;

export type ManagedProcess = {
  kind: ManagedProcessKind;
  state: ManagedProcessState;
  processId: number | null;
  detail: string | null;
};

export type ServerOperation = {
  id: string;
  kind: ServerOperationKind;
  phase: ServerOperationPhase;
  actor: string;
  startedAt: string;
  finishedAt: string | null;
  success: boolean;
  message: string;
};

export type ServerState = {
  game: ManagedProcess;
  windrosePlusDashboard: ManagedProcess;
  watchdogMode: WatchdogMode;
  watchdogEnabled: boolean;
  maintenanceMode: boolean;
  activeOperation: ServerOperation | null;
  operationLog: string[];
};

export type ServerCard = {
  id: string;
  name: string;
  installDir: string;
  isActive: boolean;
  autoStartOnAppLaunch: boolean;
  game: ManagedProcess;
  windrosePlusDashboard: ManagedProcess;
  windrosePlusActive: boolean;
  rconConfigured: boolean;
  installDirectoryExists: boolean;
};

export type ServerInventory = {
  activeServerId: string;
  servers: ServerCard[];
};

export type ServerRegistrationMode = 'adopt' | 'install';

export type ServerRegistration = {
  name?: string;
  installDir: string;
  mode: ServerRegistrationMode;
  activate: boolean;
};

export type ServerRegistrationResponse = {
  inventory: ServerInventory;
  operation: ServerOperation | null;
};

export type FolderPickerResponse = {
  path: string;
};

export type SettingsPathPickerKind = 'steamCmdPath' | 'backupDirectory';

export type HostMetrics = {
  cpuPercent: number;
  ramUsedBytes: number;
  ramTotalBytes: number;
  diskFreeBytes: number;
  diskTotalBytes: number;
  diskRoot: string;
};

export type ProcessMetrics = {
  processId: number;
  cpuPercent: number;
  ramBytes: number;
  uptimeSeconds: number | null;
};

export type ServerMetrics = {
  host: HostMetrics;
  process: ProcessMetrics | null;
  timestamp: string;
};

export type RconResult = {
  success: boolean;
  message: string;
};

export type Player = {
  name: string;
  alive: boolean;
  x: number;
  y: number;
  z: number;
  online?: boolean;
  rconName?: string | null;
};

export type WindroseStatus = {
  serverName: string;
  windrosePlusVersion: string;
  players: Player[];
  multipliers: Record<string, number>;
};

export type MultiplierMetadata = {
  key: string;
  highRisk: boolean;
  rebuildRequired: boolean;
  disabled: boolean;
};

export type WorldMultipliers = {
  keys: MultiplierMetadata[];
  values: Record<string, number>;
};

export type WorldMultiplierValues = Record<string, number>;

export type PakStatus = {
  wrapper_present: boolean;
  multipliers_pak_present: boolean;
  curvetables_pak_present: boolean;
  stale: boolean;
  stale_reason: string | null;
};

export type WorldConfigFile = {
  id: string;
  name: string;
  path: string;
  exists: boolean;
  content: Record<string, unknown>;
};

export type WorldConfigState = {
  files: WorldConfigFile[];
};

export type WorldBoolParameter = {
  key: string;
  tagName: string;
  label: string;
  value: boolean;
};

export type WorldFloatParameter = {
  key: string;
  tagName: string;
  label: string;
  value: number;
};

export type WorldTagParameter = {
  key: string;
  tagName: string;
  label: string;
  selectedTagName: string;
  options: string[];
};

export type WorldSettingsState = {
  path: string;
  exists: boolean;
  boolParameters: WorldBoolParameter[];
  floatParameters: WorldFloatParameter[];
  tagParameters: WorldTagParameter[];
};

export type WorldSettingsUpdate = {
  boolParameters?: Record<string, boolean>;
  floatParameters?: Record<string, number>;
  tagParameters?: Record<string, string>;
};

export type MapInfo = {
  ready: boolean;
  error: string | null;
  generation: unknown;
  worldMinX?: number | null;
  worldMaxX?: number | null;
  worldMinY?: number | null;
  worldMaxY?: number | null;
  tileSize?: number | null;
  maxZoom?: number | null;
  islandBounds?: {
    minX?: number | null;
    maxX?: number | null;
    minY?: number | null;
    maxY?: number | null;
  } | null;
};

export type MapLive = {
  players: Player[];
  mobs?: MapPoint[];
  pointsOfInterest?: MapPoint[];
  nodes?: MapPoint[];
  timestamp?: number | null;
};

export type MapLandmass = {
  name: string;
  kind: string;
  x: number;
  y: number;
  width: number;
  height: number;
  rotation?: number;
};

export type MapLayout = {
  source: string;
  generatedAt?: string | null;
  landmasses: MapLandmass[];
};

export type MapState = {
  info: MapInfo;
  layout?: MapLayout | null;
  live: MapLive;
};

export type MapPoint = {
  name: string;
  kind: string;
  x: number;
  y: number;
  z: number;
  icon?: string | null;
};

export type ModInfo = {
  fileName: string;
  displayName: string;
  enabled: boolean;
  sizeBytes: number;
  installedUtc: string | null;
  companionFiles: string[];
  nexusModId: number | null;
  nexusUrl: string | null;
};

export type ModsState = {
  modDirectory: string;
  mods: ModInfo[];
};

export type BackupEntry = {
  name: string;
  fullPath: string;
  mode: string;
  createdAt: string | null;
  note: string | null;
  sourceProfile: string | null;
};

export type BackupsState = {
  directory: string;
  runnerAvailable: boolean;
  runner?: string;
  timeZoneId?: string;
  hourlyTaskName: string;
  dailyTaskName: string;
  backups: BackupEntry[];
};

export type BackupRunResult = {
  success: boolean;
  message: string;
  standardOutput: string;
  standardError: string;
};

export type AuditEntry = {
  timestamp: string;
  admin: string;
  action: string;
  target: string;
  success: boolean;
  message: string;
  durationMs: number;
};

export type RconLogEntry = {
  command: string;
  status: string;
  message: string;
  timestamp: string | null;
};

export type ConsoleCommand = {
  name: string;
  usage: string;
  description: string;
  category: string;
};

export type PlayerInspectKind = 'position' | 'health' | 'stamina' | 'info';
export type PlayerActionKind = 'heal' | 'feed' | 'revive' | 'kill' | 'teleport-to-death' | 'teleport-to-player';

export type WatchdogState = {
  enabled: boolean;
  mode: WatchdogMode;
};

export type Session = {
  userName: string;
  csrfToken: string;
};

export type SettingsState = {
  server: {
    host: string;
    bindAddress: string;
    port: number;
    basePath: string;
    apiBasePath: string;
  };
  windrosePlus: {
    baseUrl: string;
    configured: boolean;
    rconConfigured: boolean;
    timeoutSeconds: number;
  };
  gameServer: {
    serverDescriptionPath: string;
    serverName: string;
    isPasswordProtected: boolean;
    passwordConfigured: boolean;
    password?: string;
    maxPlayerCount: number;
    inviteCode: string;
    region: string;
    directConnectionPort: number;
  };
  operations: {
    gameDirectory: string;
    gameLauncher: string;
    windrosePlusLauncher: string;
    steamCmdPath: string;
    steamAppId: string;
    gameProcessNames: string[];
    windrosePlusProcessNames: string[];
    watchdog: {
      enabled: boolean;
      intervalSeconds: number;
      registerHostedService: boolean;
    };
    scheduledRestart: {
      enabled: boolean;
      timeOfDay: string;
      timeZoneId: string;
      updateFirst: boolean;
      actor: string;
      registerHostedService: boolean;
    };
  };
  backups: {
    directory: string;
    hourlyTaskName: string;
    dailyTaskName: string;
    registerHostedService: boolean;
    hourlyEnabled: boolean;
    dailyEnabled: boolean;
    hourlyMinute: number;
    dailyTimeOfDay: string;
    timeZoneId: string;
    actor: string;
  };
  auth: {
    configured: boolean;
    firstRunPasswordConfigured: boolean;
  };
  diagnostics: {
    windrosePlusConfigured: boolean;
    gameDirectoryExists: boolean;
    gameLauncherExists: boolean;
    windrosePlusLauncherExists: boolean;
    steamCmdExists: boolean;
    capabilities: Capability[];
  };
};

export type SettingsUpdate = {
  gameServer?: {
    serverName?: string;
    isPasswordProtected?: boolean;
    password?: string;
    maxPlayerCount?: number;
    region?: string;
    directConnectionPort?: number;
  };
  operations?: {
    steamCmdPath?: string;
    steamAppId?: string;
    watchdog?: {
      enabled?: boolean;
      intervalSeconds?: number;
    };
    scheduledRestart?: {
      enabled?: boolean;
      timeOfDay?: string;
      timeZoneId?: string;
      updateFirst?: boolean;
    };
  };
  backups?: {
    directory?: string;
    hourlyEnabled?: boolean;
    dailyEnabled?: boolean;
    hourlyMinute?: number;
    dailyTimeOfDay?: string;
    timeZoneId?: string;
  };
};

async function readJson<T>(response: Response, label: string): Promise<T> {
  if (!response.ok) {
    let detail = '';
    try {
      const text = await response.text();
      detail = text ? `: ${readErrorDetail(text)}` : '';
    } catch {
      detail = '';
    }

    throw new Error(`${label} failed: ${response.status}${detail}`);
  }

  return await response.json() as T;
}

async function readNoContent(response: Response, label: string): Promise<void> {
  if (!response.ok) {
    let detail = '';
    try {
      const text = await response.text();
      detail = text ? `: ${readErrorDetail(text)}` : '';
    } catch {
      detail = '';
    }

    throw new Error(`${label} failed: ${response.status}${detail}`);
  }
}

function readErrorDetail(text: string): string {
  try {
    const body = JSON.parse(text) as unknown;
    if (body && typeof body === 'object' && 'error' in body) {
      const error = (body as { error?: unknown }).error;
      if (typeof error === 'string' && error) {
        return error;
      }
    }
  } catch {
    return text;
  }

  return text;
}

function jsonHeaders(csrfToken?: string): Record<string, string> {
  return csrfToken
    ? { 'Content-Type': 'application/json', 'X-WRSM-CSRF': csrfToken }
    : { 'Content-Type': 'application/json' };
}

function csrfHeaders(csrfToken: string): Record<string, string> {
  return { 'X-WRSM-CSRF': csrfToken };
}

function jsonBody(value: unknown): string {
  return JSON.stringify(value);
}

export async function getHealth(fetchImpl: FetchImpl = fetch): Promise<WrsmHealth> {
  const response = await fetchImpl('/api/v1/health');
  return await readJson<WrsmHealth>(response, 'WRSM health');
}

export async function login(password: string, fetchImpl: FetchImpl = fetch): Promise<LoginResponse> {
  const response = await fetchImpl('/api/v1/auth/login', {
    method: 'POST',
    headers: jsonHeaders(),
    body: jsonBody({ password })
  });
  return await readJson<LoginResponse>(response, 'WRSM login');
}

export async function logout(csrfToken: string, fetchImpl: FetchImpl = fetch): Promise<void> {
  const response = await fetchImpl('/api/v1/auth/logout', {
    method: 'POST',
    headers: csrfHeaders(csrfToken)
  });
  await readNoContent(response, 'WRSM logout');
}

export async function getSession(fetchImpl: FetchImpl = fetch): Promise<Session> {
  const response = await fetchImpl('/api/v1/session');
  return await readJson<Session>(response, 'WRSM session');
}

export async function getStatus(fetchImpl: FetchImpl = fetch): Promise<WindroseStatus> {
  const response = await fetchImpl('/api/v1/status');
  return await readJson<WindroseStatus>(response, 'WRSM status');
}

export async function getServerState(fetchImpl: FetchImpl = fetch): Promise<ServerState> {
  const response = await fetchImpl('/api/v1/server/state');
  return await readJson<ServerState>(response, 'WRSM server state');
}

export async function getServers(fetchImpl: FetchImpl = fetch): Promise<ServerInventory> {
  const response = await fetchImpl('/api/v1/servers');
  return await readJson<ServerInventory>(response, 'WRSM servers');
}

export async function getServerMetrics(fetchImpl: FetchImpl = fetch): Promise<ServerMetrics> {
  const response = await fetchImpl('/api/v1/server/metrics');
  return await readJson<ServerMetrics>(response, 'WRSM server metrics');
}

export async function activateServer(
  id: string,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<ServerInventory> {
  const response = await fetchImpl(`/api/v1/servers/${encodeURIComponent(id)}/activate`, {
    method: 'POST',
    headers: csrfHeaders(csrfToken)
  });
  return await readJson<ServerInventory>(response, 'WRSM server activation');
}

export async function setServerAutoStart(
  id: string,
  enabled: boolean,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<ServerInventory> {
  const response = await fetchImpl(`/api/v1/servers/${encodeURIComponent(id)}/autostart`, {
    method: 'PUT',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ enabled })
  });
  return await readJson<ServerInventory>(response, 'WRSM server autostart');
}

export async function registerServer(
  registration: ServerRegistration,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<ServerRegistrationResponse> {
  const response = await fetchImpl('/api/v1/servers', {
    method: 'POST',
    headers: jsonHeaders(csrfToken),
    body: jsonBody(registration)
  });
  return await readJson<ServerRegistrationResponse>(response, 'WRSM server registration');
}

export async function selectServerFolder(
  mode: ServerRegistrationMode,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<FolderPickerResponse> {
  const response = await fetchImpl('/api/v1/servers/folder-picker', {
    method: 'POST',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ mode })
  });
  return await readJson<FolderPickerResponse>(response, 'WRSM folder picker');
}

export async function selectSettingsPath(
  kind: SettingsPathPickerKind,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<FolderPickerResponse> {
  const response = await fetchImpl('/api/v1/settings/path-picker', {
    method: 'POST',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ kind })
  });
  return await readJson<FolderPickerResponse>(response, 'WRSM settings path picker');
}

export async function removeServer(
  id: string,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<ServerInventory> {
  const response = await fetchImpl(`/api/v1/servers/${encodeURIComponent(id)}`, {
    method: 'DELETE',
    headers: csrfHeaders(csrfToken)
  });
  return await readJson<ServerInventory>(response, 'WRSM server removal');
}

export async function openServerFolder(
  id: string,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<RconResult> {
  const response = await fetchImpl(`/api/v1/servers/${encodeURIComponent(id)}/open-folder`, {
    method: 'POST',
    headers: csrfHeaders(csrfToken)
  });
  return await readJson<RconResult>(response, 'WRSM server folder');
}

export async function getCapabilities(fetchImpl: FetchImpl = fetch): Promise<Capability[]> {
  const response = await fetchImpl('/api/v1/capabilities');
  return await readJson<Capability[]>(response, 'WRSM capabilities');
}

export async function startServer(csrfToken: string, fetchImpl: FetchImpl = fetch): Promise<ServerOperation> {
  const response = await fetchImpl('/api/v1/server/start', {
    method: 'POST',
    headers: csrfHeaders(csrfToken)
  });
  return await readJson<ServerOperation>(response, 'WRSM server start');
}

export async function stopServer(csrfToken: string, fetchImpl: FetchImpl = fetch): Promise<ServerOperation> {
  const response = await fetchImpl('/api/v1/server/stop', {
    method: 'POST',
    headers: csrfHeaders(csrfToken)
  });
  return await readJson<ServerOperation>(response, 'WRSM server stop');
}

export async function restartServer(
  csrfToken: string,
  updateFirst: boolean,
  fetchImpl: FetchImpl = fetch
): Promise<ServerOperation> {
  const response = await fetchImpl('/api/v1/server/restart', {
    method: 'POST',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ updateFirst })
  });
  return await readJson<ServerOperation>(response, 'WRSM server restart');
}

export async function updateServer(
  csrfToken: string,
  startAfterUpdate: boolean,
  fetchImpl: FetchImpl = fetch
): Promise<ServerOperation> {
  const response = await fetchImpl('/api/v1/server/update', {
    method: 'POST',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ startAfterUpdate })
  });
  return await readJson<ServerOperation>(response, 'WRSM server update');
}

export async function setWatchdog(
  csrfToken: string,
  enabled: boolean,
  fetchImpl: FetchImpl = fetch
): Promise<WatchdogState> {
  const response = await fetchImpl('/api/v1/server/watchdog', {
    method: 'PUT',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ enabled })
  });
  return await readJson<WatchdogState>(response, 'WRSM Auto Restart update');
}

export async function getServerOperationLog(fetchImpl: FetchImpl = fetch): Promise<string[]> {
  return await getOperationLog(fetchImpl);
}

export async function getOperationLog(fetchImpl: FetchImpl = fetch): Promise<string[]> {
  const response = await fetchImpl('/api/v1/logs/operation');
  return await readJson<string[]>(response, 'WRSM operation log');
}

export async function getWatchdog(fetchImpl: FetchImpl = fetch): Promise<WatchdogState> {
  const response = await fetchImpl('/api/v1/server/watchdog');
  return await readJson<WatchdogState>(response, 'WRSM Auto Restart');
}

export async function getPlayers(fetchImpl: FetchImpl = fetch): Promise<Player[]> {
  return await getJsonWithTimeout<Player[]>('/api/v1/players', 'WRSM players', 'WRSM players timed out', fetchImpl);
}

export async function inspectPlayer(
  name: string,
  kind: PlayerInspectKind,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<RconResult> {
  const response = await fetchImpl(`/api/v1/players/${encodeURIComponent(name)}/inspect`, {
    method: 'POST',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ kind })
  });
  return await readJson<RconResult>(response, 'WRSM player inspect');
}

export async function setPlayerSpeed(
  name: string,
  multiplier: number,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<RconResult> {
  const response = await fetchImpl(`/api/v1/players/${encodeURIComponent(name)}/speed`, {
    method: 'POST',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ multiplier })
  });
  return await readJson<RconResult>(response, 'WRSM player speed');
}

async function fetchWithTimeout(
  input: RequestInfo | URL,
  init: RequestInit | undefined,
  timeoutMs: number,
  timeoutMessage: string,
  fetchImpl: FetchImpl
): Promise<Response> {
  const controller = new AbortController();
  const timer = setTimeout(() => {
    controller.abort(new Error(timeoutMessage));
  }, timeoutMs);

  try {
    return await fetchImpl(input, { ...(init ?? {}), signal: controller.signal });
  } finally {
    clearTimeout(timer);
  }
}

async function getJsonWithTimeout<T>(
  input: RequestInfo | URL,
  label: string,
  timeoutMessage: string,
  fetchImpl: FetchImpl
): Promise<T> {
  const response = await fetchWithTimeout(
    input,
    undefined,
    LIVE_READ_TIMEOUT_MS,
    timeoutMessage,
    fetchImpl
  );
  return await readJson<T>(response, label);
}

export async function runPlayerAction(
  name: string,
  action: PlayerActionKind,
  csrfToken: string,
  target?: string,
  fetchImpl: FetchImpl = fetch
): Promise<RconResult> {
  const response = await fetchImpl(`/api/v1/players/${encodeURIComponent(name)}/actions/${encodeURIComponent(action)}`, {
    method: 'POST',
    headers: jsonHeaders(csrfToken),
    body: target ? jsonBody({ target }) : undefined
  });
  return await readJson<RconResult>(response, 'WRSM player action');
}

export async function readPlayerAttribute(
  name: string,
  attribute: string,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<RconResult> {
  const response = await fetchImpl(
    `/api/v1/players/${encodeURIComponent(name)}/attributes/${encodeURIComponent(attribute)}/read`,
    {
      method: 'POST',
      headers: jsonHeaders(csrfToken)
    }
  );
  return await readJson<RconResult>(response, 'WRSM player attribute read');
}

export async function setPlayerAttribute(
  name: string,
  attribute: string,
  value: number,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<RconResult> {
  const response = await fetchImpl(
    `/api/v1/players/${encodeURIComponent(name)}/attributes/${encodeURIComponent(attribute)}`,
    {
      method: 'PUT',
      headers: jsonHeaders(csrfToken),
      body: jsonBody({ value })
    }
  );
  return await readJson<RconResult>(response, 'WRSM player attribute set');
}

export async function getWorldMultipliers(fetchImpl: FetchImpl = fetch): Promise<WorldMultipliers> {
  return await getJsonWithTimeout<WorldMultipliers>(
    '/api/v1/world/multipliers',
    'WRSM world multipliers',
    'WRSM world controls timed out',
    fetchImpl
  );
}

export async function updateWorldMultipliers(
  values: WorldMultiplierValues,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<RconResult> {
  const response = await fetchImpl('/api/v1/world/multipliers', {
    method: 'PUT',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ values })
  });
  return await readJson<RconResult>(response, 'WRSM world multipliers update');
}

export async function applyWorldPreset(
  name: string,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<RconResult> {
  const response = await fetchImpl(`/api/v1/world/presets/${encodeURIComponent(name)}/apply`, {
    method: 'POST',
    headers: csrfHeaders(csrfToken)
  });
  return await readJson<RconResult>(response, 'WRSM world preset apply');
}

export async function getWorldConfig(fetchImpl: FetchImpl = fetch): Promise<WorldConfigState> {
  return await getJsonWithTimeout<WorldConfigState>(
    '/api/v1/world/config',
    'WRSM world config',
    'WRSM world config timed out',
    fetchImpl
  );
}

export async function updateWorldConfig(
  id: string,
  content: Record<string, unknown>,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<WorldConfigFile> {
  const response = await fetchImpl(`/api/v1/world/config/${encodeURIComponent(id)}`, {
    method: 'PUT',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ content })
  });
  return await readJson<WorldConfigFile>(response, 'WRSM world config update');
}

export async function getWorldSettings(fetchImpl: FetchImpl = fetch): Promise<WorldSettingsState> {
  return await getJsonWithTimeout<WorldSettingsState>(
    '/api/v1/world/settings',
    'WRSM world settings',
    'WRSM world settings timed out',
    fetchImpl
  );
}

export async function updateWorldSettings(
  settings: WorldSettingsUpdate,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<WorldSettingsState> {
  const response = await fetchImpl('/api/v1/world/settings', {
    method: 'PUT',
    headers: jsonHeaders(csrfToken),
    body: jsonBody(settings)
  });
  return await readJson<WorldSettingsState>(response, 'WRSM world settings update');
}

export async function getPakStatus(fetchImpl: FetchImpl = fetch): Promise<PakStatus> {
  return await getJsonWithTimeout<PakStatus>('/api/v1/world/pak-status', 'WRSM pak status', 'WRSM pak status timed out', fetchImpl);
}

export async function getMap(fetchImpl: FetchImpl = fetch): Promise<MapState> {
  return await getJsonWithTimeout<MapState>('/api/v1/map', 'WRSM map', 'WRSM map timed out', fetchImpl);
}

export async function generateMap(csrfToken: string, fetchImpl: FetchImpl = fetch): Promise<RconResult> {
  const response = await fetchImpl('/api/v1/map/generate', {
    method: 'POST',
    headers: csrfHeaders(csrfToken)
  });
  return await readJson<RconResult>(response, 'WRSM map generate');
}

export async function exportMap(csrfToken: string, fetchImpl: FetchImpl = fetch): Promise<RconResult> {
  const response = await fetchImpl('/api/v1/map/export', {
    method: 'POST',
    headers: csrfHeaders(csrfToken)
  });
  return await readJson<RconResult>(response, 'WRSM map export');
}

export async function getMods(fetchImpl: FetchImpl = fetch): Promise<ModsState> {
  const response = await fetchImpl('/api/v1/mods');
  return await readJson<ModsState>(response, 'WRSM mods');
}

export async function setModEnabled(
  fileName: string,
  enabled: boolean,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<ModsState> {
  const response = await fetchImpl(`/api/v1/mods/${encodeURIComponent(fileName)}/enabled`, {
    method: 'PUT',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ enabled })
  });
  return await readJson<ModsState>(response, 'WRSM mod update');
}

export async function getBackups(fetchImpl: FetchImpl = fetch): Promise<BackupsState> {
  const response = await fetchImpl('/api/v1/backups');
  return await readJson<BackupsState>(response, 'WRSM backups');
}

export async function runBackup(
  mode: 'Hourly' | 'Daily',
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<BackupRunResult> {
  const response = await fetchImpl('/api/v1/backups/run', {
    method: 'POST',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ mode })
  });
  return await readJson<BackupRunResult>(response, 'WRSM backup run');
}

export async function getAuditLog(fetchImpl: FetchImpl = fetch): Promise<AuditEntry[]> {
  const response = await fetchImpl('/api/v1/logs/audit');
  return await readJson<AuditEntry[]>(response, 'WRSM audit log');
}

export async function getRconLog(fetchImpl: FetchImpl = fetch): Promise<RconLogEntry[]> {
  return await getJsonWithTimeout<RconLogEntry[]>('/api/v1/logs/rcon', 'WRSM RCON log', 'WRSM RCON log timed out', fetchImpl);
}

export async function getConsoleCommands(fetchImpl: FetchImpl = fetch): Promise<ConsoleCommand[]> {
  return await getJsonWithTimeout<ConsoleCommand[]>(
    '/api/v1/console/commands',
    'WRSM console commands',
    'WRSM console commands timed out',
    fetchImpl
  );
}

export async function sendRcon(
  command: string,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<RconResult> {
  const response = await fetchImpl('/api/v1/console/rcon', {
    method: 'POST',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ command })
  });
  return await readJson<RconResult>(response, 'WRSM RCON command');
}

export async function sendAnnouncement(
  message: string,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<RconResult> {
  const response = await fetchWithTimeout(
    '/api/v1/announcements',
    {
      method: 'POST',
      headers: jsonHeaders(csrfToken),
      body: jsonBody({ message })
    },
    ANNOUNCEMENT_TIMEOUT_MS,
    'WRSM announcement timed out',
    fetchImpl
  );
  return await readJson<RconResult>(response, 'WRSM announcement');
}

export async function getSettings(fetchImpl: FetchImpl = fetch): Promise<SettingsState> {
  const response = await fetchImpl('/api/v1/settings');
  return await readJson<SettingsState>(response, 'WRSM settings');
}

export async function updateSettings(
  settings: SettingsUpdate,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<SettingsState> {
  const response = await fetchImpl('/api/v1/settings', {
    method: 'PUT',
    headers: jsonHeaders(csrfToken),
    body: jsonBody(settings)
  });
  return await readJson<SettingsState>(response, 'WRSM settings update');
}
