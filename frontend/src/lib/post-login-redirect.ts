/**
 * Resuming a "connect an app" consent after sign-in. Only the opaque consent request id is
 * remembered, never a free-form path, so this cannot become an open redirect. Kept in
 * sessionStorage so it survives the Google sign-in round trip (which lands on /dashboard),
 * registration and onboarding. It expires with the request (15 minutes) and is cleared once the
 * consent page has loaded it.
 */
const KEY = 'mymascada.pendingConsent';
const LIFETIME_MS = 15 * 60 * 1000;

/** Consent request ids are 32 random bytes, base64url without padding. */
const CONSENT_ID = /^[A-Za-z0-9_-]{43}$/;

export function isConsentId(value: string | null | undefined): value is string {
  return !!value && CONSENT_ID.test(value);
}

export function consentPath(id: string): string {
  return `/oauth/consent?interaction=${encodeURIComponent(id)}`;
}

/** The login link for a consent request that needs the user to sign in first. */
export function loginPathForConsent(id: string): string {
  return `/auth/login?consent=${encodeURIComponent(id)}`;
}

/**
 * @param serverExpiresAt The request's expiry from the API (epoch ms) when known; otherwise the
 * lifetime counts from when this browser first saw the request.
 */
export function rememberPendingConsent(id: string | null | undefined, serverExpiresAt?: number): void {
  if (typeof window === 'undefined') return;
  if (isConsentId(id)) {
    const known = serverExpiresAt !== undefined && Number.isFinite(serverExpiresAt);
    // Keep the expiry from when this request was first seen, even once it has passed: reloading
    // the login page must not give an expired request a new lifetime.
    const stored = readStored();
    if (stored?.id === id && (!known || stored.expiresAt <= serverExpiresAt!)) return;
    const expiresAt = known ? serverExpiresAt! : Date.now() + LIFETIME_MS;
    window.sessionStorage.setItem(KEY, JSON.stringify({ id, expiresAt }));
  } else {
    window.sessionStorage.removeItem(KEY);
  }
}

/**
 * Forgets the pending consent. With an id, only when that request is the one stored, so a late
 * answer for an older request never clears a newer one.
 */
export function forgetPendingConsent(id?: string): void {
  if (typeof window === 'undefined') return;
  if (id !== undefined && readStored()?.id !== id) return;
  window.sessionStorage.removeItem(KEY);
}

/**
 * Where to go after signing in, registering or finishing onboarding: the pending consent page
 * while it is still valid, otherwise null. Does not clear it; the consent page does.
 */
export function pendingPostLoginRedirect(): string | null {
  if (typeof window === 'undefined') return null;
  const stored = readStored();
  // An expired entry is kept (so it is not restarted) but never resumed.
  return stored && stored.expiresAt > Date.now() ? consentPath(stored.id) : null;
}

/** The stored consent id and its expiry (expired or not), or null when absent or unreadable. */
function readStored(): { id: string; expiresAt: number } | null {
  try {
    const stored = JSON.parse(window.sessionStorage.getItem(KEY) ?? 'null') as
      | { id?: string; expiresAt?: number }
      | null;
    if (stored && isConsentId(stored.id) && typeof stored.expiresAt === 'number') {
      return { id: stored.id, expiresAt: stored.expiresAt };
    }
  } catch {
    // Unreadable entry: treat as absent.
  }
  return null;
}
