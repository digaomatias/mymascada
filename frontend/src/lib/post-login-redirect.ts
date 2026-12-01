/**
 * Resuming a "connect an app" consent after sign-in. Only the opaque consent request id is
 * remembered, never a free-form path, so this cannot become an open redirect. Kept in
 * sessionStorage so it survives the Google sign-in round trip, which lands back on /dashboard.
 */
const KEY = 'mymascada.pendingConsent';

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
    window.sessionStorage.setItem(KEY, id);
  } else {
    window.sessionStorage.removeItem(KEY);
  }
}

export function forgetPendingConsent(): void {
  if (typeof window === 'undefined') return;
  window.sessionStorage.removeItem(KEY);
}

/** Where to go after signing in: the pending consent page once, otherwise null. */
export function consumePostLoginRedirect(): string | null {
  if (typeof window === 'undefined') return null;
  const id = window.sessionStorage.getItem(KEY);
  window.sessionStorage.removeItem(KEY);
  return isConsentId(id) ? consentPath(id) : null;
}
