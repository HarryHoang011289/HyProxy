// What this page knows about the proxy, kept up to date while the page is open.
import { ApiError, call } from './api.js';

const requestsToKeep = 500;

export const state = {
  /** The settings, in the same form as in config.json, and the version they are. */
  config: null,
  version: '',
  /** The latest answer of /api/live. */
  live: null,
  /** Requests, newest first. */
  requests: [],
};

let whenSaved = () => {};

export function onSaved(action) {
  whenSaved = action;
}

/** Asks the proxy what is new. */
export async function refresh() {
  const known = state.requests[0]?.id ?? 0;
  let live = await call('GET', `/api/live?after=${known}`);
  if (state.live !== null && live.started !== state.live.started) {
    // The service was restarted and counts from 1 again.
    state.requests = [];
    live = await call('GET', '/api/live');
  }

  if (live.version !== state.version) {
    const expected = state.version;
    const fresh = await call('GET', '/api/config');
    // A completed save wins over an older poll still in flight.
    if (state.version === expected) Object.assign(state, fresh);
  }

  state.live = live;
  state.requests = [...live.requests.reverse(), ...state.requests].slice(0, requestsToKeep);
}

export function forget() {
  Object.assign(state, { config: null, version: '', live: null, requests: [] });
}

/**
 * Remembers a part of the settings while the user edits it.
 * @param part Picks that part, such as config => config.log.
 * @returns A function that tells whether the part is still the same.
 */
export function remember(part) {
  const before = JSON.stringify(part(state.config));
  return () => JSON.stringify(part(state.config)) === before;
}

/**
 * Changes the settings. They take effect at once.
 * @param change Gets a copy of the settings and edits it.
 * @param isSame From remember(). If somebody else has changed the same part in the meantime, nothing is saved.
 */
export async function save(change, isSame = () => true) {
  if (state.live.sync.role === 'follower') throw new Error('Edit these settings on the publisher.');
  for (let firstTry = true; ; firstTry = false) {
    if (!isSame()) {
      throw new ApiError(409, { message: 'This was changed somewhere else in the meantime. Open it again to see how it is now.' });
    }

    const config = structuredClone(state.config);
    change(config);
    try {
      Object.assign(state, await call('PUT', '/api/config', { config, basedOn: state.version }));
      whenSaved();
      return;
    } catch (error) {
      if (error.status !== 409 || !firstTry) {
        throw error;
      }

      // Something else was changed a moment ago. Get that, then try once more.
      Object.assign(state, await call('GET', '/api/config'));
    }
  }
}

// A full replacement must never be retried against a version the operator hasn't reviewed.
export async function replaceConfig(operation, body, basedOn) {
  Object.assign(state, await call('POST', '/api/config/' + operation, { ...body, basedOn }));
  whenSaved();
}
