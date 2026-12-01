'use client';

import { useCallback, useEffect, useState } from 'react';
import { useTranslations, useFormatter } from 'next-intl';
import { toast } from 'sonner';
import { ComputerDesktopIcon, GlobeAltIcon, LinkIcon } from '@heroicons/react/24/outline';
import { AppLayout } from '@/components/app-layout';
import { Card, CardContent } from '@/components/ui/card';
import { Button } from '@/components/ui/button';
import { BackButton } from '@/components/ui/back-button';
import { ConfirmationDialog } from '@/components/ui/confirmation-dialog';
import { useAuthGuard } from '@/hooks/use-auth-guard';
import { apiClient, ConnectedApp } from '@/lib/api-client';

const cardClass =
  'rounded-[26px] border border-ink-200 bg-white/92 shadow-[0_20px_46px_-30px_rgba(47,129,112,0.20)] backdrop-blur-xs';

export default function ConnectedAppsPage() {
  const { shouldRender, isAuthResolved } = useAuthGuard();
  const t = useTranslations('connectedApps.settings');
  const tCommon = useTranslations('common');
  const format = useFormatter();

  const [apps, setApps] = useState<ConnectedApp[] | null>(null);
  const [failed, setFailed] = useState(false);
  const [pendingDisconnect, setPendingDisconnect] = useState<ConnectedApp | null>(null);
  const [disconnecting, setDisconnecting] = useState(false);

  const load = useCallback(
    () =>
      apiClient.getConnectedApps().then(
        (loaded) => {
          setFailed(false);
          setApps(loaded);
        },
        () => setFailed(true)
      ),
    []
  );

  useEffect(() => {
    if (isAuthResolved) void load();
  }, [isAuthResolved, load]);

  const disconnect = async () => {
    if (!pendingDisconnect) return;
    setDisconnecting(true);
    try {
      await apiClient.disconnectConnectedApp(pendingDisconnect.id);
      toast.success(t('disconnected', { app: pendingDisconnect.name }));
      setPendingDisconnect(null);
      await load();
    } catch {
      toast.error(t('disconnectFailed'));
    } finally {
      setDisconnecting(false);
    }
  };

  if (!shouldRender) return null;

  return (
    <AppLayout>
      <div className="mb-6 lg:mb-8">
        <BackButton variant="link" href="/settings" label={t('backToSettings')} />
        <h1 className="font-[var(--font-dash-sans)] text-3xl font-semibold tracking-[-0.03em] text-ink-900 sm:text-[2.1rem]">
          {t('title')}
        </h1>
        <p className="mt-1.5 text-[15px] text-ink-500">{t('subtitle')}</p>
      </div>

      <Card className={cardClass}>
        <CardContent className="p-6">
          {failed ? (
            <div className="flex items-center justify-between gap-4">
              <p className="text-ink-600">{t('loadFailed')}</p>
              <Button variant="secondary" onClick={() => void load()}>
                {tCommon('retry')}
              </Button>
            </div>
          ) : apps === null ? (
            <div className="animate-pulse space-y-3" role="status" aria-label={tCommon('loading')}>
              <div className="h-5 w-1/2 rounded bg-ink-200" />
              <div className="h-4 w-1/3 rounded bg-ink-200" />
            </div>
          ) : apps.length === 0 ? (
            <div className="flex items-start gap-4">
              <div className="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-ink-100">
                <LinkIcon className="h-6 w-6 text-ink-500" />
              </div>
              <div>
                <h2 className="text-lg font-semibold text-ink-900">{t('emptyTitle')}</h2>
                <p className="mt-1 text-sm text-ink-500">{t('emptyBody')}</p>
                <p className="mt-3 rounded-lg bg-ink-50 px-3 py-2 font-mono text-sm text-ink-700">
                  {t('serverUrl', { url: `${process.env.NEXT_PUBLIC_API_URL || 'http://localhost:5126'}/mcp` })}
                </p>
              </div>
            </div>
          ) : (
            <ul className="divide-y divide-ink-100">
              {apps.map((app) => {
                const Icon = app.destination === 'localhost' ? ComputerDesktopIcon : GlobeAltIcon;
                return (
                  <li key={app.id} className="flex flex-col gap-3 py-4 first:pt-0 last:pb-0 sm:flex-row sm:items-center">
                    <div className="flex flex-1 items-start gap-4">
                      <div className="flex h-12 w-12 shrink-0 items-center justify-center rounded-xl bg-gradient-to-br from-primary-500 to-primary-600">
                        <Icon className="h-6 w-6 text-white" />
                      </div>
                      <div className="min-w-0">
                        <h2 className="truncate text-base font-semibold text-ink-900">{app.name}</h2>
                        <p className="text-sm text-ink-500">
                          {app.destination === 'localhost'
                            ? t('destinationLocal')
                            : app.destination === 'claude.ai'
                              ? t('destinationClaude')
                              : t('destinationUnknown')}
                          {app.connectedAt &&
                            ` · ${t('connectedOn', {
                              date: format.dateTime(new Date(app.connectedAt), { dateStyle: 'medium' }),
                            })}`}
                        </p>
                        <p className="mt-1 text-sm text-ink-700">
                          {app.canMakeChanges ? t('accessReadWrite') : t('accessReadOnly')}
                        </p>
                      </div>
                    </div>
                    <Button variant="secondary" onClick={() => setPendingDisconnect(app)}>
                      {t('disconnect')}
                    </Button>
                  </li>
                );
              })}
            </ul>
          )}
        </CardContent>
      </Card>

      <ConfirmationDialog
        isOpen={pendingDisconnect !== null}
        onClose={() => !disconnecting && setPendingDisconnect(null)}
        onConfirm={disconnect}
        title={t('disconnectConfirmTitle', { app: pendingDisconnect?.name ?? '' })}
        description={t('disconnectConfirmBody')}
        confirmText={t('disconnect')}
        cancelText={tCommon('cancel')}
        variant="danger"
      />
    </AppLayout>
  );
}
