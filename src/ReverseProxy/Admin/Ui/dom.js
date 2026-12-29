// Small helpers that build the page. Text always goes in as text, never as HTML: much of what
// this page shows (paths, host names) was sent by strangers.

/** Creates an element: h('button', { class: 'primary', onclick: save }, 'Save') */
export function h(tag, properties = {}, ...children) {
  const element = document.createElement(tag);
  const { value, ...others } = properties;
  for (const [name, setting] of Object.entries(others)) {
    if (name.startsWith('on')) {
      element.addEventListener(name.slice(2), setting);
    } else if (typeof setting === 'boolean' && name in element) {
      element[name] = setting;
    } else if (setting !== null && setting !== undefined && setting !== false) {
      element.setAttribute(name, setting);
    }
  }

  element.append(...present(children));
  if (value !== undefined) {
    element.value = value; // Last, because a <select> needs its options first.
  }

  return element;
}

export function svg(tag, attributes = {}, ...children) {
  const element = document.createElementNS('http://www.w3.org/2000/svg', tag);
  for (const [name, setting] of Object.entries(attributes)) {
    element.setAttribute(name, setting);
  }

  element.append(...present(children));
  return element;
}

/** Replaces everything inside an element. */
export function fill(element, ...children) {
  element.replaceChildren(...present(children));
}

function present(children) {
  return children.flat(Infinity).filter(child => child !== null && child !== undefined && child !== false);
}

/** Calls draw only when the data is different from last time, so that buttons keep the focus while nothing changes. */
export function drawWhenChanged(draw) {
  let last;
  return data => {
    const now = JSON.stringify(data);
    if (now !== last) {
      last = now;
      draw(data);
    }
  };
}

const shapes = {
  ok: ['M8 1a7 7 0 1 0 0 14A7 7 0 0 0 8 1Z', 'M4.8 8.2 7 10.4l4.2-4.6'],
  error: ['M8 1a7 7 0 1 0 0 14A7 7 0 0 0 8 1Z', 'M5.6 5.6l4.8 4.8M10.4 5.6l-4.8 4.8'],
  warning: ['M7.1 1.9a1 1 0 0 1 1.8 0l6 11.1a1 1 0 0 1-.9 1.5H2a1 1 0 0 1-.9-1.5Z', 'M8 5.8v3.6M8 11.8v.1'],
  info: ['M8 1a7 7 0 1 0 0 14A7 7 0 0 0 8 1Z', 'M8 7.4v3.8M8 4.7v.1'],
  blocked: ['M8 1a7 7 0 1 0 0 14A7 7 0 0 0 8 1Z', 'M4.6 8h6.8'],
  off: ['M8 1a7 7 0 1 0 0 14A7 7 0 0 0 8 1Z', 'M4.6 8h6.8'],
  unknown: ['M8 1.8a6.2 6.2 0 1 0 0 12.4A6.2 6.2 0 0 0 8 1.8Z', 'M8 5v3.4l2 1.6'],
  up: ['', 'M8 12.5v-9M4 7l4-4 4 4'],
  down: ['', 'M8 3.5v9M4 9l4 4 4-4'],
  remove: ['', 'M4 4l8 8M12 4l-8 8'],
};

/** A small picture. It never stands alone: text beside it says the same thing. */
export function icon(name) {
  const [body, lines] = shapes[name];
  return svg('svg', { class: `icon ${name}`, viewBox: '0 0 16 16', 'aria-hidden': 'true' },
    svg('path', { class: 'body', d: body }), svg('path', { class: 'lines', d: lines }));
}

export function iconButton(name, label, onclick, disabled = false) {
  return h('button', { type: 'button', class: 'quiet square', title: label, 'aria-label': label, disabled, onclick }, icon(name));
}

const numbers = new Intl.NumberFormat();
export const count = (number, one, many = `${one}s`) => `${numbers.format(number)} ${number === 1 ? one : many}`;
export const formatNumber = number => numbers.format(number);

export function formatBytes(bytes) {
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let unit = 0;
  while (bytes >= 1000 && unit < units.length - 1) {
    bytes /= 1024;
    unit++;
  }

  return `${bytes >= 10 || unit === 0 ? Math.round(bytes) : bytes.toFixed(1)} ${units[unit]}`;
}

export function formatDuration(milliseconds) {
  if (milliseconds < 1000) {
    return `${Math.round(milliseconds)} ms`;
  }

  const seconds = milliseconds / 1000;
  return seconds < 60 ? `${seconds.toFixed(1)} s`
    : seconds < 3600 ? `${Math.floor(seconds / 60)} min ${Math.round(seconds % 60)} s`
    : `${Math.floor(seconds / 3600)} h ${Math.floor(seconds % 3600 / 60)} min`;
}

const two = number => String(number).padStart(2, '0');
export const formatClock = (date, seconds = true) => `${two(date.getHours())}:${two(date.getMinutes())}${seconds ? `:${two(date.getSeconds())}` : ''}`;
export const formatDay = date => `${date.getFullYear()}-${two(date.getMonth() + 1)}-${two(date.getDate())}`;

/** Only the time for today, otherwise with the date. */
export const formatTime = date => formatDay(date) === formatDay(new Date()) ? formatClock(date) : `${formatDay(date)} ${formatClock(date)}`;
