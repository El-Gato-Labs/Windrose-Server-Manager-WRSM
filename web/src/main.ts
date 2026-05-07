import './styles.css';
import { renderApp } from './render';

const root = document.querySelector<HTMLElement>('#app');

if (!root) {
  throw new Error('WRSM root element not found');
}

void renderApp(root);
