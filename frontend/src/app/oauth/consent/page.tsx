'use client';

import { Suspense, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { useRouter, useSearchParams } from 'next/navigation';
import Link from 'next/link';
import { useTranslations } from 'next-intl';
import {
  ArrowTopRightOnSquareIcon,
  CheckCircleIcon,
  ComputerDesktopIcon,
  ExclamationCircleIcon,
  ExclamationTriangleIcon,
  EyeIcon,
  PencilSquareIcon,
} from '@heroicons/react/24/outline';
import { Card, CardContent } from '@/components/ui/card';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import { AppIcon } from '@/components/app-icon';
import { useAuth } from '@/contexts/auth-context';
import { apiClient, ConnectedAppConsentRequest } from '@/lib/api-client';
import { redirectToUrl } from '@/lib/navigation-utils';
import {
  forgetPendingConsent,
  isConsentId,
  loginPathForConsent,
  rememberPendingConsent,
} from '@/lib/post-login-redirect';

type Status = 'loading' | 'ready' | 'submitting' | 'unavailable' | 'otherBrowser' | 'error';

function ConsentContent() {
  const t = useTranslations('connectedApps.consent');
  const router = useRouter();
  const searchParams = useSearchParams();
  const { isAuthenticated, isLoading: authLoading, logout } = useAuth();

  const interaction = searchParams.get('interaction');
  // Everything shown belongs to one consent request id. State left over from another request
  // (the URL changed, or a late response) is never shown or submitted.
  const [state, setState] = useState<{
    interaction: string | null;
    status: Status;
    request: ConnectedAppConsentRequest | null;
    allowChanges: boolean;
  }>({ interaction: null, status: 'loading', request: null, allowChanges: false });
  const current =
    state.interaction === interaction
      ? state
      : { interaction, status: 'loading' as Status, request: null, allowChanges: false };
  const { status, request, allowChanges } = current;
  // Only ever updates the request this render belongs to: a late answer for an earlier request
  // must not touch (or relabel) the state of the one now on screen.
  const setStatus = (next: Status) =>
    setState((s) => (s.interaction === interaction ? { ...s, status: next } : s));
  const setAllowChanges = (next: boolean) => setState((s) => ({ ...s, allowChanges: next }));
  // Which request (and how many reloads) the latest description call is for.
  const loadingFor = useRef<string | null>(null);
  const [reloads, setReloads] = useState(0);

  const validId = isConsentId(interaction);

  // The request currently on screen, read after awaits so a late answer for another one is ignored.
  // Updated during commit (layout effect), before any pending response can be handled.
  const shownInteraction = useRef(interaction);
  useLayoutEffect(() => {
    shownInteraction.current = interaction;
  }, [interaction]);

  useEffect(() => {
    if (!isConsentId(interaction) || authLoading) return;
    if (!isAuthenticated) {
      // The API puts the request's own expiry in the URL; resume it after sign-in only until then.
      const expires = Number(searchParams.get('expires'));
      rememberPendingConsent(interaction, Number.isFinite(expires) && expires > 0 ? expires : undefined);
      router.replace(loginPathForConsent(interaction));
      return;
    }
    const key = `${interaction}#${reloads}`;
    if (loadingFor.current === key) return;
    loadingFor.current = key;

    apiClient
      .describeConnectedAppConsent(interaction)
      .then((described) => {
        if (loadingFor.current !== key) return;
        forgetPendingConsent(interaction);
        setState({ interaction, status: 'ready', request: described, allowChanges: false });
      })
      .catch((error: { status?: number }) => {
        if (loadingFor.current !== key) return;
        // Expired, used, or started elsewhere: do not resume it after the next sign-in.
        if (error?.status === 404 || error?.status === 403) forgetPendingConsent(interaction);
        setState({
          interaction,
          status: error?.status === 404 ? 'unavailable' : error?.status === 403 ? 'otherBrowser' : 'error',
          request: null,
          allowChanges: false,
        });
      });
  }, [interaction, reloads, authLoading, isAuthenticated, router, searchParams]);

  const decide = async (approve: boolean) => {
    if (!isConsentId(interaction) || !request || status !== 'ready') return;
    const decidedFor = interaction;
    setStatus('submitting');
    try {
      const { continueUrl } = await apiClient.decideConnectedAppConsent(
        interaction,
        approve,
        approve && allowChanges,
        request.accountId
      );
      if (shownInteraction.current !== decidedFor) return;
      if (!redirectToUrl(continueUrl)) setStatus('error');
    } catch (error) {
      if (shownInteraction.current !== decidedFor) return;
      const code = (error as { status?: number })?.status;
      if (code === 409) {
        // Signed in as someone else in another tab, or already answered: show the request again
        // (for the current account), or that it is no longer available.
        setStatus('loading');
        setReloads((n) => n + 1);
        return;
      }
      setStatus(code === 404 ? 'unavailable' : code === 403 ? 'otherBrowser' : 'error');
    }
  };

  const switchAccount = async () => {
    if (!isConsentId(interaction)) return;
    // The server's expiry for this request, so an abandoned switch never outlives it.
    rememberPendingConsent(interaction, request ? Date.parse(request.expiresAt) : undefined);
    await logout();
    router.replace(loginPathForConsent(interaction));
  };

  if (!validId || status === 'unavailable' || status === 'otherBrowser' || status === 'error') {
    const titleKey =
      status === 'error' ? 'errorTitle' : status === 'otherBrowser' ? 'otherBrowserTitle' : 'unavailableTitle';
    const bodyKey =
      status === 'error' ? 'errorBody' : status === 'otherBrowser' ? 'otherBrowserBody' : 'unavailableBody';
    return (
      <div className="text-center">
        <div className="mx-auto mb-6 flex h-14 w-14 items-center justify-center rounded-2xl bg-red-50">
          <ExclamationCircleIcon className="h-7 w-7 text-red-600" />
        </div>
        <h1 className="mb-2 text-xl font-semibold text-ink-900">
          {t(titleKey)}
        </h1>
        <p className="mb-6 text-ink-600">
          {t(bodyKey)}
        </p>
        <Link href="/dashboard" className="text-sm font-medium text-primary-600 hover:text-primary-800">
          {t('goToDashboard')}
        </Link>
      </div>
    );
  }

  if (status === 'loading' || !request) {
    return (
      <div className="py-10 text-center text-ink-600" role="status">
        {t('loading')}
      </div>
    );
  }

  const destination =
    request.destination === 'claude.ai'
      ? t('destinationClaude')
      : request.destination === 'localhost'
        ? t('destinationLocal', { host: request.redirectHost })
        : t('destinationUnknown');

  return (
    <div>
      <h1 className="text-xl font-semibold text-ink-900">
        {t('title', { app: request.clientName })}
      </h1>
      <p className="mt-1 text-sm text-ink-600">
        {t('signedInAs', { email: request.accountEmail })}{' '}
        <button
          type="button"
          onClick={switchAccount}
          className="font-medium text-primary-600 hover:text-primary-800"
        >
          {t('switchAccount')}
        </button>
      </p>

      <div className="mt-5 flex gap-3 rounded-lg border border-amber-200 bg-amber-50 p-3">
        <ExclamationTriangleIcon className="h-5 w-5 shrink-0 text-amber-600" />
        <p className="text-sm text-amber-900">{t('unverifiedWarning', { app: request.clientName })}</p>
      </div>

      <div className="mt-5 space-y-3">
        <div className="flex gap-3">
          <EyeIcon className="h-5 w-5 shrink-0 text-ink-500" />
          <div>
            <p className="text-sm font-medium text-ink-900">{t('readTitle')}</p>
            <p className="text-sm text-ink-600">{t('readBody')}</p>
          </div>
        </div>

        {request.writeRequested && (
          <label htmlFor="allow-changes" className="flex cursor-pointer gap-3 rounded-lg border border-ink-200 p-3">
            <PencilSquareIcon className="h-5 w-5 shrink-0 text-ink-500" />
            <span className="flex-1">
              <span className="block text-sm font-medium text-ink-900">{t('writeTitle')}</span>
              <span className="block text-sm text-ink-600">{t('writeBody')}</span>
            </span>
            <Checkbox id="allow-changes" checked={allowChanges} onCheckedChange={setAllowChanges} />
          </label>
        )}

        <div className="flex gap-3">
          {request.destination === 'localhost' ? (
            <ComputerDesktopIcon className="h-5 w-5 shrink-0 text-ink-500" />
          ) : (
            <ArrowTopRightOnSquareIcon className="h-5 w-5 shrink-0 text-ink-500" />
          )}
          <p className="text-sm text-ink-600">{destination}</p>
        </div>
      </div>

      <div className="mt-6 flex flex-col-reverse gap-3 sm:flex-row sm:justify-end">
        <Button variant="secondary" onClick={() => decide(false)} disabled={status === 'submitting'}>
          {t('deny')}
        </Button>
        <Button onClick={() => decide(true)} loading={status === 'submitting'} disabled={status === 'submitting'}>
          <CheckCircleIcon className="mr-2 h-5 w-5" />
          {t('allow')}
        </Button>
      </div>

      <p className="mt-5 text-xs text-ink-500">{t('disconnectHint')}</p>
    </div>
  );
}

export default function OAuthConsentPage() {
  return (
    <div className="flex min-h-dvh items-center justify-center bg-surface-alt px-4 py-12">
      <div className="w-full max-w-md space-y-6">
        <div className="flex justify-center">
          <AppIcon size={48} />
        </div>
        <Card>
          <CardContent className="p-6 sm:p-8">
            <Suspense fallback={null}>
              <ConsentContent />
            </Suspense>
          </CardContent>
        </Card>
      </div>
    </div>
  );
}
