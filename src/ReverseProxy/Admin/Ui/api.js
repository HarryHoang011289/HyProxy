// Talks to the proxy. The session key stays in this browser tab and is sent along with every request.

const storage = 'reverse-proxy-key';
const accountStorage = 'reverse-proxy-account';
let key = sessionStorage.getItem(storage);
let whenSignedOut = () => {};

export class ApiError extends Error {
  constructor(status, answer) {
    super(answer?.message ?? `The proxy answered with an unexpected error (${status}).`);
    this.status = status;
    /** What is wrong with the settings, as [{ field, message }]. */
    this.problems = answer?.problems ?? [];
  }
}

export const isSignedIn = () => key !== null;

export function onSignedOut(action) {
  whenSignedOut = action;
}

export const currentName = () => sessionStorage.getItem(accountStorage) ?? 'admin';

export function useKey(newKey, name = currentName()) {
  key = newKey;
  if (key === null) {
    sessionStorage.removeItem(storage);
    sessionStorage.removeItem(accountStorage);
  } else {
    sessionStorage.setItem(storage, key);
    sessionStorage.setItem(accountStorage, name);
  }
}

export async function call(method, path, body) {
  const headers = {};
  const usedKey = key;
  if (usedKey !== null) {
    headers.Authorization = `Bearer ${usedKey}`;
  }

  if (body !== undefined) {
    headers['Content-Type'] = 'application/json';
  }

  let response;
  let answer = null;
  try {
    response = await fetch(path, { method, headers, body: JSON.stringify(body) });
    const text = await response.text();
    answer = text === '' ? null : JSON.parse(text);
  } catch {
    if (response === undefined) {
      throw new ApiError(0, { message: 'The proxy does not answer. Is the ReverseProxy service running?' });
    }
  }

  // A late answer to a request with an old key says nothing about the new one.
  if (response.status === 401 && usedKey !== null && usedKey === key) {
    useKey(null);
    whenSignedOut();
  }

  if (!response.ok) {
    throw new ApiError(response.status, answer);
  }

  return answer;
}
