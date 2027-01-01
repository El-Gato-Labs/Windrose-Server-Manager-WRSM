type FetchImpl = typeof fetch;

// Longer than WRSM itself waits for WindrosePlus (15 s for a command, 9 s for a page), so its own answer arrives first.
const ANNOUNCEMENT_TIMEOUT_MS = 20000;
const LIVE_READ_TIMEOUT_MS = 10000;

export type WrsmHealth = {
  status: string;
  app: string;
  version: string;
  windrosePlus?: {
    status: string;
    version?: string;
    // Set when the heartbeat files are the source: why the status is "stale" (old heartbeat or game not running).
    reason?: string | null;
    lastHeartbeat?: string | null;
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
export type WatchdogMode = 'Enabled' | 'Disabled' | 'Suspended' | 'PausedByOperation' | number;
export type ServerOperationKind =
  | 'None'
  | 'Start'
  | 'Stop'
  | 'Restart'
  | 'RestartWithUpdate'
  | 'UpdateWhileStopped'
  | 'Restore'
  | 'ConfigChange'
  | number;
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
  | 'Restoring'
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
  watchdogSuspendedReason: string | null;
  maintenanceMode: boolean;
  activeOperation: ServerOperation | null;
  operationLog: string[];
  // Set while the game process is up but has stopped answering (ISO time since when). Older servers omit it.
  notRespondingSince?: string | null;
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
  readable: boolean;
  error: string | null;
  content: Record<string, unknown> | null;
  // Lowercase hex SHA-256 of the file bytes (null when the file is missing). A save sends it back as expectedVersion.
  version: string | null;
};

export type WorldConfigState = {
  files: WorldConfigFile[];
  worldDescriptionError: string | null;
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
  readable: boolean;
  error: string | null;
  // Version of WorldDescription.json as loaded (null when unavailable); a save sends it back as expectedVersion.
  version: string | null;
  boolParameters: WorldBoolParameter[];
  floatParameters: WorldFloatParameter[];
  tagParameters: WorldTagParameter[];
};

export type WorldSettingsUpdate = {
  boolParameters?: Record<string, boolean>;
  floatParameters?: Record<string, number>;
  tagParameters?: Record<string, string>;
};

/**
 * Guards for a config write. `expectedVersion` is the version the editor loaded; the server refuses the save with a 409
 * when the file changed since. `force` saves a ServerDescription.json whose WorldIslandId matches no world in this
 * install, which makes the game create a new world.
 */
export type WorldWriteOptions = {
  expectedVersion?: string | null;
  force?: boolean;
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
  /** 'legacy' or 'north-up'; any other value means the tiles use a layout this WRSM build cannot place markers on. */
  orientation?: string | null;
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
  /** Where the live data came from; absent from servers that do not report it. */
  source?: 'plugin' | 'companion' | 'files' | 'api' | 'none';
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

export type BackupMode = 'Hourly' | 'Daily' | 'Weekly' | 'Manual' | 'PreUpdate' | 'PreRestore';
export type BackupRunMode = 'Hourly' | 'Daily' | 'Manual';

export type BackupEntry = {
  id: string;
  name: string;
  fullPath: string;
  mode: BackupMode;
  createdAt: string | null;
  note: string | null;
  sourceProfile: string | null;
  sizeBytes: number;
  complete: boolean;
  legacy: boolean;
  serverName: string | null;
  serverId: string | null;
  // False when the backup holds no world save data, so restoring it could not bring a world back.
  hasWorld: boolean;
  // True when the server was running while the copy was taken; null when that was not recorded.
  takenWhileRunning: boolean | null;
};

export type BackupsState = {
  directory: string;
  runnerAvailable: boolean;
  runner?: string;
  timeZoneId?: string;
  hourlyTaskName: string;
  dailyTaskName: string;
  // Set when an interrupted restore left the saves in a state that needs attention; recoveryBlocked stops new backups and restores.
  recoveryNotice: string | null;
  recoveryBlocked: boolean;
  backups: BackupEntry[];
};

export type BackupRunResult = {
  success: boolean;
  message: string;
  standardOutput: string;
  standardError: string;
  backupId: string | null;
  complete: boolean;
  skippedFileCount: number;
  nothingToBackUp: boolean;
  hasWorld: boolean;
  takenWhileRunning: boolean | null;
};

/**
 * Each override answers one kind of refusal and is sent only after the admin agreed to that refusal:
 * `allowIncomplete` for a backup that is missing files, `allowOtherInstall` for a backup taken from another install (or
 * one that does not say where it came from), and `force` only for a backup whose save data would make the server
 * generate a new world.
 */
export type BackupRestoreOptions = {
  includeMods?: boolean;
  allowIncomplete?: boolean;
  allowOtherInstall?: boolean;
  force?: boolean;
};

export type BackupRestoreResult = {
  success: boolean;
  message: string;
  preRestoreBackupId: string | null;
};

export type BackupDeleteResult = {
  success: boolean;
  message: string;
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
  suspendedReason: string | null;
};

export type Session = {
  userName: string;
  csrfToken: string;
  // False while WRSM runs without a password; there is nothing to sign out of then.
  authEnabled?: boolean;
};

export type PlayerPolicy = 'Postpone' | 'WarnThenRestart' | 'Force';

export type TimeZoneOption = {
  id: string;
  displayName: string;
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
    stopTimeoutSeconds: number;
    watchdog: {
      enabled: boolean;
      intervalSeconds: number;
      maxRestarts: number;
      restartWindowMinutes: number;
      registerHostedService: boolean;
    };
    scheduledRestart: {
      enabled: boolean;
      timeOfDay: string;
      // Empty means the host's local time.
      timeZoneId: string;
      effectiveTimeZoneId: string;
      updateFirst: boolean;
      whenPlayersOnline: PlayerPolicy;
      maxPostponeMinutes: number;
      // Minutes before the restart at which players are warned, largest first.
      warningMinutes: number[];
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
    // Empty means the host's local time.
    timeZoneId: string;
    effectiveTimeZoneId: string;
    // How many backups of each kind are kept; 0 keeps all of them.
    hourlyKeep: number;
    dailyKeep: number;
    safetyKeep: number;
    actor: string;
  };
  alerts: {
    enabled: boolean;
    // The URL itself is never returned.
    webhookConfigured: boolean;
    serverDown: boolean;
    operationFailed: boolean;
    backupFailed: boolean;
    lowDisk: boolean;
    updateAvailable: boolean;
    playerActivity: boolean;
    lowDiskGigabytes: number;
  };
  updates: {
    checkEnabled: boolean;
    intervalHours: number;
  };
  hostTimeZoneId: string;
  timeZones: TimeZoneOption[];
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
    stopTimeoutSeconds?: number;
    watchdog?: {
      enabled?: boolean;
      intervalSeconds?: number;
      maxRestarts?: number;
      restartWindowMinutes?: number;
    };
    scheduledRestart?: {
      enabled?: boolean;
      timeOfDay?: string;
      timeZoneId?: string;
      updateFirst?: boolean;
      whenPlayersOnline?: PlayerPolicy;
      maxPostponeMinutes?: number;
      warningMinutes?: number[];
    };
  };
  backups?: {
    directory?: string;
    hourlyEnabled?: boolean;
    dailyEnabled?: boolean;
    hourlyMinute?: number;
    dailyTimeOfDay?: string;
    timeZoneId?: string;
    hourlyKeep?: number;
    dailyKeep?: number;
    safetyKeep?: number;
  };
  alerts?: {
    enabled?: boolean;
    webhookUrl?: string;
    serverDown?: boolean;
    operationFailed?: boolean;
    backupFailed?: boolean;
    lowDisk?: boolean;
    updateAvailable?: boolean;
    playerActivity?: boolean;
    lowDiskGigabytes?: number;
  };
  updates?: {
    checkEnabled?: boolean;
    intervalHours?: number;
  };
};

export type UpdateComponent = {
  // Null when it could not be determined.
  installed: string | null;
  latest: string | null;
  updateAvailable: boolean;
  error: string | null;
};

export type UpdateStatus = {
  game: UpdateComponent;
  windrosePlus: UpdateComponent;
  checkedAt: string | null;
  checking: boolean;
};

export type StartupState = {
  // False in a development run, where there is no installed WRSM to start.
  supported: boolean;
  enabled: boolean;
};

export type PlayerHistoryEntry = {
  name: string;
  firstSeen: string;
  lastSeen: string;
  sessions: number;
  totalSeconds: number;
  online: boolean;
};

export type PlayerSession = {
  name: string;
  joinedAt: string;
  // Null while the player is still connected.
  leftAt: string | null;
  durationSeconds: number;
};

export type PlayerHistory = {
  // False when WindrosePlus has written no activity log for the selected server.
  available: boolean;
  days: number;
  players: PlayerHistoryEntry[];
  sessions: PlayerSession[];
};

export type RestartSource = 'manual' | 'schedule';

export type PendingRestart = {
  id: string;
  // ISO 8601 UTC instant at which the restart runs.
  executeAt: string;
  updateFirst: boolean;
  reason: string | null;
  actor: string;
  source: RestartSource;
  // Minutes-before values for which an in-game warning went out.
  warningsSent: number[];
  lastWarningError: string | null;
};

export type RestartCountdownRequest = {
  minutes: number;
  updateFirst: boolean;
  reason?: string;
};

export type CancelRestartResult = {
  cancelled: boolean;
};

export const WRSM_RESTARTED_MESSAGE = 'WRSM was restarted. Reload this page to continue.';

/**
 * Failure reported by a WRSM API call. `status` and `detail` (the server's `error` text, empty when the
 * response carried none) let callers react to specific conflicts; `body` is the parsed JSON body when there was one.
 */
export class ApiError extends Error {
  readonly status: number;
  readonly detail: string;
  readonly body: unknown;

  constructor(message: string, status: number, detail: string, body: unknown) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.detail = detail;
    this.body = body;
  }
}

type ErrorPayload = {
  detail: string;
  body: unknown;
  // True when the response described the failure. A 403 without a description is a CSRF rejection.
  described: boolean;
};

async function readErrorPayload(response: Response): Promise<ErrorPayload> {
  let text = '';
  try {
    text = await response.text();
  } catch {
    return { detail: '', body: null, described: false };
  }

  if (!text.trim()) {
    return { detail: '', body: null, described: false };
  }

  let body: unknown;
  try {
    body = JSON.parse(text);
  } catch {
    return { detail: text, body: null, described: true };
  }

  const error = body !== null && typeof body === 'object' ? (body as { error?: unknown }).error : undefined;
  if (typeof error === 'string' && error) {
    return { detail: error, body, described: true };
  }

  return { detail: text, body, described: false };
}

async function apiFailure(response: Response, label: string): Promise<ApiError> {
  const payload = await readErrorPayload(response);

  // The auth-off CSRF token is random per WRSM process, so a tab that outlived a restart gets a bare 403.
  if (response.status === 403 && !payload.described) {
    return new ApiError(WRSM_RESTARTED_MESSAGE, response.status, '', payload.body);
  }

  const detail = payload.detail ? `: ${payload.detail}` : '';
  return new ApiError(`${label} failed: ${response.status}${detail}`, response.status, payload.detail, payload.body);
}

async function readJson<T>(response: Response, label: string): Promise<T> {
  if (!response.ok) {
    throw await apiFailure(response, label);
  }

  return await response.json() as T;
}

async function readNoContent(response: Response, label: string): Promise<void> {
  if (!response.ok) {
    throw await apiFailure(response, label);
  }
}

function jsonHeaders(csrfToken?: string): Record<string, string> {
  return csrfToken
    ? { 'Content-Type': 'application/json', 'X-WRSM-CSRF': csrfToken }
    : { 'Content-Type': 'application/json' };
}

function csrfHeaders(csrfToken: string): Record<string, string> {
  return { 'X-WRSM-CSRF': csrfToken };
}

/** Names the server a lifecycle action was confirmed for; the server refuses it (409) if another server is active by then. */
export const SERVER_ID_HEADER = 'X-WRSM-Server-Id';

function withServerId(headers: Record<string, string>, serverId: string | undefined): Record<string, string> {
  return serverId ? { ...headers, [SERVER_ID_HEADER]: serverId } : headers;
}

function jsonBody(value: unknown): string {
  return JSON.stringify(value);
}

// Only the guards the caller actually has go on the wire: no version means the server does not check one.
function writeGuards(options: WorldWriteOptions): WorldWriteOptions {
  return {
    ...(options.expectedVersion ? { expectedVersion: options.expectedVersion } : {}),
    ...(options.force ? { force: true } : {})
  };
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

export async function startServer(
  csrfToken: string,
  serverId?: string,
  fetchImpl: FetchImpl = fetch
): Promise<ServerOperation> {
  const response = await fetchImpl('/api/v1/server/start', {
    method: 'POST',
    headers: withServerId(csrfHeaders(csrfToken), serverId)
  });
  return await readJson<ServerOperation>(response, 'WRSM server start');
}

export async function stopServer(
  csrfToken: string,
  serverId?: string,
  fetchImpl: FetchImpl = fetch
): Promise<ServerOperation> {
  const response = await fetchImpl('/api/v1/server/stop', {
    method: 'POST',
    headers: withServerId(csrfHeaders(csrfToken), serverId)
  });
  return await readJson<ServerOperation>(response, 'WRSM server stop');
}

export async function restartServer(
  csrfToken: string,
  updateFirst: boolean,
  serverId?: string,
  fetchImpl: FetchImpl = fetch
): Promise<ServerOperation> {
  const response = await fetchImpl('/api/v1/server/restart', {
    method: 'POST',
    headers: withServerId(jsonHeaders(csrfToken), serverId),
    body: jsonBody({ updateFirst })
  });
  return await readJson<ServerOperation>(response, 'WRSM server restart');
}

/** The restart countdown that is running, or null when none is. */
export async function getPendingRestart(fetchImpl: FetchImpl = fetch): Promise<PendingRestart | null> {
  const response = await fetchImpl('/api/v1/server/restart/pending');
  return await readJson<PendingRestart | null>(response, 'WRSM restart countdown');
}

/** Warns players in game, then restarts the server when the countdown ends. */
export async function startRestartCountdown(
  request: RestartCountdownRequest,
  csrfToken: string,
  serverId?: string,
  fetchImpl: FetchImpl = fetch
): Promise<PendingRestart> {
  const response = await fetchImpl('/api/v1/server/restart/countdown', {
    method: 'POST',
    headers: withServerId(jsonHeaders(csrfToken), serverId),
    body: jsonBody(request)
  });
  return await readJson<PendingRestart>(response, 'WRSM restart countdown');
}

export async function cancelRestartCountdown(
  csrfToken: string,
  serverId?: string,
  fetchImpl: FetchImpl = fetch
): Promise<CancelRestartResult> {
  const response = await fetchImpl('/api/v1/server/restart/pending', {
    method: 'DELETE',
    headers: withServerId(csrfHeaders(csrfToken), serverId)
  });
  return await readJson<CancelRestartResult>(response, 'WRSM restart countdown cancel');
}

export async function updateServer(
  csrfToken: string,
  startAfterUpdate: boolean,
  serverId?: string,
  fetchImpl: FetchImpl = fetch
): Promise<ServerOperation> {
  const response = await fetchImpl('/api/v1/server/update', {
    method: 'POST',
    headers: withServerId(jsonHeaders(csrfToken), serverId),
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
  expectedPath?: string | null,
  options: WorldWriteOptions = {},
  fetchImpl: FetchImpl = fetch
): Promise<WorldConfigFile> {
  const response = await fetchImpl(`/api/v1/world/config/${encodeURIComponent(id)}`, {
    method: 'PUT',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({
      content,
      ...(expectedPath ? { expectedPath } : {}),
      ...writeGuards(options)
    })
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
  expectedPath?: string | null,
  options: Pick<WorldWriteOptions, 'expectedVersion'> = {},
  fetchImpl: FetchImpl = fetch
): Promise<WorldSettingsState> {
  const response = await fetchImpl('/api/v1/world/settings', {
    method: 'PUT',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({
      ...settings,
      ...(expectedPath ? { expectedPath } : {}),
      ...writeGuards({ expectedVersion: options.expectedVersion })
    })
  });
  return await readJson<WorldSettingsState>(response, 'WRSM world settings update');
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
  serverId?: string,
  fetchImpl: FetchImpl = fetch
): Promise<ModsState> {
  const response = await fetchImpl(`/api/v1/mods/${encodeURIComponent(fileName)}/enabled`, {
    method: 'PUT',
    headers: withServerId(jsonHeaders(csrfToken), serverId),
    body: jsonBody({ enabled })
  });
  return await readJson<ModsState>(response, 'WRSM mod update');
}

export async function getBackups(fetchImpl: FetchImpl = fetch): Promise<BackupsState> {
  const response = await fetchImpl('/api/v1/backups');
  return await readJson<BackupsState>(response, 'WRSM backups');
}

export async function runBackup(
  mode: BackupRunMode,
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

export async function restoreBackup(
  id: string,
  csrfToken: string,
  options: BackupRestoreOptions = {},
  fetchImpl: FetchImpl = fetch
): Promise<BackupRestoreResult> {
  const response = await fetchImpl('/api/v1/backups/restore', {
    method: 'POST',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ id, ...options })
  });
  return await readJson<BackupRestoreResult>(response, 'WRSM backup restore');
}

export async function deleteBackup(
  id: string,
  csrfToken: string,
  fetchImpl: FetchImpl = fetch
): Promise<BackupDeleteResult> {
  const response = await fetchImpl(`/api/v1/backups?id=${encodeURIComponent(id)}`, {
    method: 'DELETE',
    headers: csrfHeaders(csrfToken)
  });
  return await readJson<BackupDeleteResult>(response, 'WRSM backup delete');
}

/** Same-origin GET download of one backup as a zip; no CSRF header is needed, so a plain link works. */
export function backupDownloadUrl(id: string): string {
  return `/api/v1/backups/download?id=${encodeURIComponent(id)}`;
}

/**
 * Asks the server for a backup's zip and gives up on the body as soon as the answer is known to be good. A refusal
 * (401, 404, 409) is thrown as an ApiError the view can show, which a bare download link cannot do: it would save the
 * error as a file or fail without a word. The zip itself is then left to the browser's own download, which streams a
 * backup of any size to disk instead of holding it in memory. The two requests can disagree only if the backup
 * disappears in between, and that download then fails like any other.
 */
export async function checkBackupDownload(id: string, fetchImpl: FetchImpl = fetch): Promise<void> {
  const controller = new AbortController();
  try {
    const response = await fetchImpl(backupDownloadUrl(id), { signal: controller.signal });
    if (!response.ok) {
      throw await apiFailure(response, 'WRSM backup download');
    }
  } finally {
    controller.abort();
  }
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

export async function installMod(
  file: File,
  overwrite: boolean,
  csrfToken: string,
  serverId?: string,
  fetchImpl: FetchImpl = fetch
): Promise<ModsState> {
  const query = new URLSearchParams({ fileName: file.name, ...(overwrite ? { overwrite: 'true' } : {}) });
  const response = await fetchImpl(`/api/v1/mods?${query.toString()}`, {
    method: 'POST',
    headers: withServerId({ ...csrfHeaders(csrfToken), 'Content-Type': 'application/octet-stream' }, serverId),
    body: file
  });
  return await readJson<ModsState>(response, 'WRSM mod install');
}

export async function removeMod(
  fileName: string,
  csrfToken: string,
  serverId?: string,
  fetchImpl: FetchImpl = fetch
): Promise<ModsState> {
  const response = await fetchImpl(`/api/v1/mods/${encodeURIComponent(fileName)}`, {
    method: 'DELETE',
    headers: withServerId(csrfHeaders(csrfToken), serverId)
  });
  return await readJson<ModsState>(response, 'WRSM mod removal');
}

export async function getPlayerHistory(fetchImpl: FetchImpl = fetch): Promise<PlayerHistory> {
  const response = await fetchImpl('/api/v1/players/history');
  return await readJson<PlayerHistory>(response, 'WRSM player history');
}

export async function getUpdates(fetchImpl: FetchImpl = fetch): Promise<UpdateStatus> {
  const response = await fetchImpl('/api/v1/updates');
  return await readJson<UpdateStatus>(response, 'WRSM update status');
}

export async function checkForUpdates(csrfToken: string, fetchImpl: FetchImpl = fetch): Promise<UpdateStatus> {
  const response = await fetchImpl('/api/v1/updates/check', { method: 'POST', headers: csrfHeaders(csrfToken) });
  return await readJson<UpdateStatus>(response, 'WRSM update check');
}

export async function sendTestAlert(csrfToken: string, fetchImpl: FetchImpl = fetch): Promise<{ message: string }> {
  const response = await fetchImpl('/api/v1/alerts/test', { method: 'POST', headers: csrfHeaders(csrfToken) });
  return await readJson<{ message: string }>(response, 'WRSM test alert');
}

export async function getDiagnosticsBundle(fetchImpl: FetchImpl = fetch): Promise<{ content: Blob; fileName: string }> {
  const response = await fetchImpl('/api/v1/diagnostics/bundle');
  if (!response.ok) {
    throw await apiFailure(response, 'WRSM diagnostics');
  }

  const named = /filename="?([^";]+)"?/i.exec(response.headers.get('Content-Disposition') ?? '');
  return { content: await response.blob(), fileName: named?.[1] ?? 'wrsm-diagnostics.zip' };
}

export async function getStartup(fetchImpl: FetchImpl = fetch): Promise<StartupState> {
  const response = await fetchImpl('/api/v1/startup');
  return await readJson<StartupState>(response, 'WRSM startup');
}

export async function setStartup(enabled: boolean, csrfToken: string, fetchImpl: FetchImpl = fetch): Promise<StartupState> {
  const response = await fetchImpl('/api/v1/startup', {
    method: 'PUT',
    headers: jsonHeaders(csrfToken),
    body: jsonBody({ enabled })
  });
  return await readJson<StartupState>(response, 'WRSM startup');
}
