// What the service itself reported: servers going down, changed settings, failed sign-ins and so on.
import { h, fill, icon, drawWhenChanged, formatTime } from './dom.js';
import { call } from './api.js';

const levels = { error: 'Error', warning: 'Warning', info: 'Information' };

export const title = 'Events';

export function open(page) {
  const list = h('div', { class: 'table' });
  fill(page, h('header', {}, h('h1', {}, title)), h('section', {},
    h('p', { class: 'quiet-text' }, 'The latest messages since the service started. All of them are also in the Windows event log: open Event Viewer, then Windows Logs, Application, and look for the source ReverseProxy.'),
    list));

  const draw = drawWhenChanged(events => fill(list, h('table', {},
    h('thead', {}, h('tr', {}, h('th', {}, 'Time'), h('th', {}, 'Level'), h('th', {}, 'Message'), h('th', { class: 'number' }, 'Event ID'))),
    h('tbody', {}, events.map(event => h('tr', {},
      h('td', {}, formatTime(new Date(event.time))),
      h('td', {}, h('span', { class: 'with-icon' }, icon(event.level), levels[event.level])),
      h('td', { class: 'wrap' }, event.message),
      h('td', { class: 'number' }, event.id === 0 ? '' : event.id)))))));

  return () => call('GET', '/api/events').then(draw, () => {}); // The frame already shows when the proxy doesn't answer.
}
