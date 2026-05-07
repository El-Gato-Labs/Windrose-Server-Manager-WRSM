import { getWorldConfig, updateWorldConfig, type WorldConfigFile } from '../api';
import { append, el, emptyState, errorState, inFlightGuard, readOnlyNotice, type ViewContext, workspace } from '../dom';

function formatJson(value: Record<string, unknown>): string {
  return JSON.stringify(value ?? {}, null, 2);
}

function renderConfigEditor(file: WorldConfigFile, context: ViewContext, output: HTMLElement): HTMLElement {
  const editor = el('section', { className: 'config-editor' });
  const header = el('div', { className: 'config-editor__header' });
  const title = el('div', { className: 'config-editor__title' });
  append(
    title,
    el('strong', { text: file.name }),
    el('span', { text: file.path })
  );
  append(
    header,
    title,
    file.exists
      ? el('span', { className: 'status-chip status-chip--ok', text: 'Found' })
      : el('span', { className: 'status-chip status-chip--warn', text: 'New' })
  );

  const textarea = el('textarea', {
    className: 'config-editor__textarea',
    attrs: {
      'aria-label': `${file.name} JSON`
    }
  });
  textarea.value = formatJson(file.content);
  textarea.spellcheck = false;
  textarea.disabled = !context.csrfToken;

  const save = el('button', { className: 'button', text: 'Save' });
  save.type = 'button';
  save.disabled = !context.csrfToken;
  save.addEventListener('click', inFlightGuard([save], async () => {
    if (!context.csrfToken) {
      return;
    }

    let content: unknown;
    try {
      content = JSON.parse(textarea.value);
    } catch (error) {
      output.textContent = error instanceof Error ? error.message : 'Invalid JSON';
      return;
    }

    if (!content || typeof content !== 'object' || Array.isArray(content)) {
      output.textContent = 'Config JSON must be an object.';
      return;
    }

    try {
      const saved = await updateWorldConfig(file.id, content as Record<string, unknown>, context.csrfToken);
      textarea.value = formatJson(saved.content);
      output.textContent = `${saved.name} saved.`;
    } catch (error) {
      output.textContent = error instanceof Error ? error.message : 'Config save failed';
    }
  }));

  append(editor, header, textarea, el('div', { className: 'settings-actions' }, save));
  return editor;
}

export async function renderFilesView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Files');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });
  const content = el('div', { className: 'config-editor-list' });

  append(content, emptyState('Loading config files...'));
  append(root, readOnlyNotice(context.csrfToken, 'Write access is not available for config files.'), content, output);

  void getWorldConfig()
    .then((config) => {
      if (config.files.length === 0) {
        content.replaceChildren(errorState('No config files found for the selected server.'));
      } else {
        content.replaceChildren(...config.files.map((file) => renderConfigEditor(file, context, output)));
      }
    })
    .catch((error: unknown) => {
      content.replaceChildren(errorState(error instanceof Error ? error.message : 'Config files unavailable'));
    });

  return root;
}
