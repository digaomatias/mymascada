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

export function rememberPendingConsent(id: string | null | undefined): void {
  if (typeof window === 'undefined') return;
  if (isConsentId(id)) {
    // Keep the expiry from when this request was first seen; reloading the login page must not
    // extend it past the server-side lifetime.
    const existing = readPending();
    if (existing?.id === id) return;
    window.sessionStorage.setItem(KEY, JSON.stringify({ id, expiresAt: Date.now() + LIFETIME_MS }));
  } else {
    window.sessionStorage.removeItem(KEY);
  }
}

export function forgetPendingConsent(): void {
  if (typeof window === 'undefined') return;
  window.sessionStorage.removeItem(KEY);
}

/**
 * Where to go after signing in, registering or finishing onboarding: the pending consent page
 * while it is still valid, otherwise null. Does not clear it; the consent page does.
 */
export function pendingPostLoginRedirect(): string | null {
  if (typeof window === 'undefined') return null;
  const pending = readPending();
  if (pending) return consentPath(pending.id);
  forgetPendingConsent();
  return null;
}

/** The stored consent id while it has not expired, otherwise null. */
function readPending(): { id: string; expiresAt: number } | null {
  try {
    const stored = JSON.parse(window.sessionStorage.getItem(KEY) ?? 'null') as
      | { id?: string; expiresAt?: number }
      | null;
    if (stored && isConsentId(stored.id) && typeof stored.expiresAt === 'number' && stored.expiresAt > Date.now()) {
      return { id: stored.id, expiresAt: stored.expiresAt };
    }
  } catch {
    // Unreadable entry: treat as absent.
  }
  return null;
}
