import { sendAnnouncement } from '../api';
import { append, el, errorState, inFlightGuard, readOnlyNotice, type ViewContext, workspace } from '../dom';

async function submitAnnouncement(message: string, csrfToken: string, output: HTMLElement): Promise<void> {
  output.textContent = 'Sending announcement...';
  try {
    const result = await sendAnnouncement(message, csrfToken);
    output.textContent = result.message || 'Announcement sent';
  } catch (error) {
    output.textContent = error instanceof Error ? error.message : 'Announcement failed';
  }
}

function renderForm(context: ViewContext, output: HTMLElement): HTMLElement {
  const form = el('form', { className: 'form-stack' });
  const label = el('label');
  const input = el('input', { attrs: { 'aria-label': 'Announcement message', maxlength: '500' } });
  input.type = 'text';
  input.disabled = !context.csrfToken;
  input.placeholder = 'Maintenance in five minutes';

  const send = el('button', { className: 'button', text: 'Send' });
  send.type = 'submit';
  send.disabled = !context.csrfToken;
  append(label, el('span', { text: 'Message' }), input);

  const controls = [input, send];
  const submitGuard = inFlightGuard(controls, async () => {
    if (!context.csrfToken) {
      return;
    }

    const message = input.value.trim();
    if (!message) {
      output.textContent = 'Message is required.';
      return;
    }

    await submitAnnouncement(message, context.csrfToken, output);
  });

  form.addEventListener('submit', (event) => {
    event.preventDefault();
    submitGuard();
  });
  append(form, label, send);
  return form;
}

export async function renderAnnouncementsView(context: ViewContext): Promise<HTMLElement> {
  const root = workspace('Announcements');
  const output = el('p', { className: 'action-output', attrs: { role: 'status' } });

  try {
    append(
      root,
      readOnlyNotice(context.csrfToken, 'Write access is not available for announcements.'),
      renderForm(context, output),
      output
    );
  } catch (error) {
    append(root, errorState(error instanceof Error ? error.message : 'Announcements unavailable'));
  }

  return root;
}
