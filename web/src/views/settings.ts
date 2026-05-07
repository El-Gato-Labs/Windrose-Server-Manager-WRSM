import { getSettings, selectSettingsPath, updateSettings, type Capability, type SettingsPathPickerKind, type SettingsState, type SettingsUpdate } from '../api';
import { append, el, errorState, icon, inFlightGuard, readOnlyNotice, tableScroll, type ViewContext, workspace } from '../dom';

function bool(value: boolean): string {
  return value ? 'Yes' : 'No';
}

function field(label: string, control: HTMLElement): HTMLElement {
  return el('label', { className: 'settings-field' }, el('span', { text: label }), control);
}

function textInput(label: string, value: string, ariaLabel = label): HTMLInputElement {
  const input = el('input', { attrs: { 'aria-label': ariaLabel } });
  input.type = 'text';
  input.value = value;
  return input;
}

function timeInput(label: string, value: string, ariaLabel = label): HTMLInputElement {
  const input = el('input', { attrs: { 'aria-label': ariaLabel } });
  input.type = 'time';
  input.value = value;
  return input;
}

function numberInput(label: string, value: number, min: number, max: number, ariaLabel = label): HTMLInputElement {
  const input = el('input', { attrs: { 'aria-label': ariaLabel } });
  input.type = 'number';
  input.min = String(min);
  input.max = String(max);
  input.value = String(value);
  return input;
}

function passwordInput(label: string, ariaLabel = label): HTMLInputElement {
  const input = el('input', { attrs: { 'aria-label': ariaLabel, autocomplete: 'new-password' } });
  input.type = 'password';
  return input;
}

function passwordInputWithToggle(input: HTMLInputElement): HTMLElement {
  const toggle = el('button', { className: 'password-toggle', attrs: { 'aria-label': 'Show server password' } });
  toggle.type = 'button';
  append(toggle, icon('eye'), icon('eye-off'));
  toggle.addEventListener('click', () => {
    const showing = input.type === 'password';
    input.type = showing ? 'text' : 'password';
    toggle.classList.toggle('password-toggle--visible', showing);
    toggle.setAttribute('aria-label', showing ? 'Hide server password' : 'Show server password');
  });

  return el('div', { className: 'password-field' }, input, toggle);
}

function pathInputWithPicker(
  input: HTMLInputElement,
  label: string,
  kind: SettingsPathPickerKind,
  context: ViewContext,
  output: HTMLElement
): HTMLElement {
  const choose = el('button', { className: 'icon-button path-picker-button', attrs: { 'aria-label': `Choose ${label}`, title: `Choose ${label}` } });
  choose.type = 'button';
  choose.disabled = !context.csrfToken;
  append(choose, icon(kind === 'backupDirectory' ? 'folder-open' : 'file-text'));
  choose.addEventListener('click', () => {
    if (!context.csrfToken) {
      return;
    }

    inFlightGuard([choose], async () => {
      output.textContent = `Choosing ${label}...`;
      try {
        const result = await selectSettingsPath(kind, context.csrfToken as string);
        input.value = result.path;
        output.textContent = `${label} selected.`;
      } catch (error) {
        output.textContent = error instanceof Error ? error.message : `${label} picker failed`;
      }
    })();
  });

  return el('div', { className: 'path-picker-field' }, input, choose);
}

function checkbox(label: string, checked: boolean, ariaLabel = label): HTMLInputElement {
  const input = el('input', { attrs: { 'aria-label': ariaLabel } });
  input.type = 'checkbox';
  input.checked = checked;
  return input;
}

function capabilityTone(capability: Capability): string {
  return capability.available ? 'status-chip--ok' : 'status-chip--warn';
}

function capabilityName(capability: Capability): string {
  return capability.name.replace(/watchdog/gi, 'auto-restart');
}

function renderCapabilities(capabilities: Capability[]): HTMLElement {
  const table = el('table', { className: 'data-table diagnostics-table' });
  append(
    table,
    el(
      'thead',
      {},
      el(
        'tr',
        {},
        el('th', { text: 'Capability' }),
        el('th', { text: 'State' }),
        el('th', { text: 'Source' }),
        el('th', { text: 'Detail' })
      )
    ),
    el(
      'tbody',
      {},
      ...capabilities.map((capability) => el(
        'tr',
        {},
        el('th', { text: capabilityName(capability) }),
        el('td', {}, el('span', { className: `status-chip ${capabilityTone(capability)}`, text: capability.available ? 'Ready' : 'Unavailable' })),
        el('td', { text: capability.source }),
        el('td', { text: capability.reason })
      ))
    )
  );
  return tableScroll(table);
}

function renderReadOnlySummary(settings: SettingsState): HTMLElement {
  const summary = el('section', { className: 'settings-summary', attrs: { 'aria-label': 'Read-only paths' } });
  append(
    summary,
    el('div', {}, el('span', { text: 'Game' }), el('strong', { text: settings.operations.gameDirectory })),
    el('div', {}, el('span', { text: 'Launcher' }), el('strong', { text: settings.operations.gameLauncher })),
    el('div', {}, el('span', { text: 'WindrosePlus' }), el('strong', { text: settings.windrosePlus.baseUrl })),
    el('div', {}, el('span', { text: 'RCON' }), el('strong', { text: settings.windrosePlus.rconConfigured ? 'Configured' : 'Missing' })),
    el('div', {}, el('span', { text: 'Description' }), el('strong', { text: settings.gameServer.serverDescriptionPath }))
  );
  return summary;
}

function renderSettingsForm(settings: SettingsState, context: ViewContext, output: HTMLElement): HTMLElement {
  const form = el('form', { className: 'settings-form' });

  const serverName = textInput('Server name', settings.gameServer.serverName, 'Server name');
  const serverPasswordProtected = checkbox('Password protected', settings.gameServer.isPasswordProtected, 'Server password protected');
  const serverPassword = passwordInput('Server password', 'Server password');
  serverPassword.value = settings.gameServer.password ?? '';
  serverPassword.placeholder = settings.gameServer.passwordConfigured ? 'Configured' : '';
  const maxPlayerCount = numberInput('Max players', settings.gameServer.maxPlayerCount || 8, 1, 128, 'Max player count');
  const serverRegion = textInput('Region', settings.gameServer.region, 'Server region');
  const directConnectionPort = numberInput('Direct connection port', settings.gameServer.directConnectionPort || 7777, 1, 65535, 'Direct connection port');
  const steamCmdPath = textInput('SteamCMD path', settings.operations.steamCmdPath);
  const steamAppId = textInput('Steam app id', settings.operations.steamAppId);
  const watchdogEnabled = checkbox('Auto Restart', settings.operations.watchdog.enabled, 'Auto Restart enabled');
  const watchdogInterval = numberInput('Auto Restart interval', settings.operations.watchdog.intervalSeconds, 5, 3600);
  const scheduledRestartEnabled = checkbox('Scheduled restart', settings.operations.scheduledRestart.enabled, 'Scheduled restart enabled');
  const scheduledRestartTime = timeInput('Scheduled restart time', settings.operations.scheduledRestart.timeOfDay, 'Scheduled restart time');
  const scheduledRestartUpdateFirst = checkbox('Update first', settings.operations.scheduledRestart.updateFirst, 'Update before scheduled restart');
  const scheduledRestartTimeZone = textInput('Restart time zone', settings.operations.scheduledRestart.timeZoneId, 'Scheduled restart time zone');
  const backupDirectory = textInput('Backup directory', settings.backups.directory, 'Backup directory');
  const hourlyEnabled = checkbox('Hourly backup', settings.backups.hourlyEnabled, 'Hourly backup enabled');
  const hourlyMinute = numberInput('Hourly minute', settings.backups.hourlyMinute, 0, 59, 'Hourly backup minute');
  const dailyEnabled = checkbox('Daily backup', settings.backups.dailyEnabled, 'Daily backup enabled');
  const dailyTime = timeInput('Daily backup time', settings.backups.dailyTimeOfDay, 'Daily backup time');
  const backupTimeZone = textInput('Backup time zone', settings.backups.timeZoneId, 'Backup time zone');
  const save = el('button', { className: 'button', text: 'Save settings' });
  save.type = 'submit';
  save.disabled = !context.csrfToken;

  append(
    form,
    el('section', { className: 'settings-group', attrs: { id: 'settings-server-identity', tabindex: '-1' } },
      el('h3', { text: 'Server identity' }),
      field('Server name', serverName),
      field('Password protected', serverPasswordProtected),
      field('Password', passwordInputWithToggle(serverPassword)),
      field('Max players', maxPlayerCount),
      field('Region', serverRegion),
      field('Direct port', directConnectionPort)
    ),
    el('section', { className: 'settings-group' },
      el('h3', { text: 'Operations' }),
      field('SteamCMD path', pathInputWithPicker(steamCmdPath, 'SteamCMD path', 'steamCmdPath', context, output)),
      field('Steam app id', steamAppId),
      field('Auto Restart', watchdogEnabled),
      field('Interval seconds', watchdogInterval)
    ),
    el('section', { className: 'settings-group', attrs: { id: 'settings-automation', tabindex: '-1' } },
      el('h3', { text: 'Scheduled restart' }),
      field('Enabled', scheduledRestartEnabled),
      field('Time', scheduledRestartTime),
      field('Update first', scheduledRestartUpdateFirst),
      field('Time zone', scheduledRestartTimeZone)
    ),
    el('section', { className: 'settings-group' },
      el('h3', { text: 'Backups' }),
      field('Directory', pathInputWithPicker(backupDirectory, 'backup directory', 'backupDirectory', context, output)),
      field('Hourly enabled', hourlyEnabled),
      field('Hourly minute', hourlyMinute),
      field('Daily enabled', dailyEnabled),
      field('Daily time', dailyTime),
      field('Time zone', backupTimeZone)
    ),
    el('div', { className: 'settings-actions' }, save)
  );

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    if (!context.csrfToken) {
      return;
    }

    const patch: SettingsUpdate = {
      gameServer: {
        serverName: serverName.value,
        isPasswordProtected: serverPasswordProtected.checked,
        maxPlayerCount: Number(maxPlayerCount.value),
        region: serverRegion.value,
        directConnectionPort: Number(directConnectionPort.value)
      },
      operations: {
        steamCmdPath: steamCmdPath.value,
        steamAppId: steamAppId.value,
        watchdog: {
          enabled: watchdogEnabled.checked,
          intervalSeconds: Number(watchdogInterval.value)
        },
        scheduledRestart: {
          enabled: scheduledRestartEnabled.checked,
          timeOfDay: scheduledRestartTime.value,
          timeZoneId: scheduledRestartTimeZone.value,
          updateFirst: scheduledRestartUpdateFirst.checked
        }
      },
      backups: {
        directory: backupDirectory.value,
        hourlyEnabled: hourlyEnabled.checked,
        hourlyMinute: Number(hourlyMinute.value),
        dailyEnabled: dailyEnabled.checked,
        dailyTimeOfDay: dailyTime.value,
        timeZoneId: backupTimeZone.value
      }
    };
    if (serverPassword.value.length > 0 && patch.gameServer) {
      patch.gameServer.password = serverPassword.value;
    }

    inFlightGuard([save], async () => {
      output.textContent = 'Saving settings...';
      try {
        await updateSettings(patch, context.csrfToken as string);
        output.textContent = 'Settings saved.';
        context.refresh();
      } catch (error) {
        output.textContent = error instanceof Error ? error.message : 'Settings save failed';
      }
    })();
  });

  return form;
}

export async function renderSettingsView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Settings');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });

  async function refreshSettings(): Promise<void> {
    try {
      const settings = await getSettings();
      const children = [
        readOnlyNotice(context.csrfToken, 'Write access is not available for settings.'),
        renderReadOnlySummary(settings),
        renderSettingsForm(settings, context, output),
        output,
        el('h3', { text: 'Diagnostics' }),
        renderCapabilities(settings.diagnostics.capabilities)
      ].filter((child): child is HTMLElement => child !== null);
      root.replaceChildren(...children);
    } catch (error) {
      root.replaceChildren(errorState(error instanceof Error ? error.message : 'Settings unavailable'));
    }
  }

  root.addEventListener('wrsm:view-refresh', () => {
    void refreshSettings();
  });

  await refreshSettings();
  return root;
}
