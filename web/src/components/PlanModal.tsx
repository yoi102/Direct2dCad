import React, { useEffect, useState } from 'react';
import { Check, Receipt, Sparkles, X } from 'lucide-react';
import { api } from '../api/client';
import { useI18n } from '../i18n/translations';
import type { BillingEventDto, WorkspacePlanTier, WorkspaceUsageDto } from '../types/api';

interface PlanModalProps {
  workspaceId: string;
  usage: WorkspaceUsageDto;
  canManage: boolean;
  onUpdated: (usage: WorkspaceUsageDto) => void;
  onClose: () => void;
  onNotify: (msg: string, kind?: 'info' | 'success' | 'error') => void;
}

const PLANS: { tier: WorkspacePlanTier; price: string; drawings: string; storage: string; members: string; shares: string; aiDaily: string }[] = [
  { tier: 'Free', price: '$0', drawings: '25', storage: '100 MB', members: '3', shares: '5', aiDaily: '30/day' },
  { tier: 'Pro', price: '$29/mo', drawings: '500', storage: '2 GB', members: '10', shares: '50', aiDaily: '300/day' },
  { tier: 'Team', price: '$99/mo', drawings: '5,000', storage: '20 GB', members: '50', shares: '500', aiDaily: '2,000/day' },
  { tier: 'Enterprise', price: 'Custom', drawings: '100,000', storage: '500 GB', members: '1,000', shares: '10,000', aiDaily: '50,000/day' },
];

export const PlanModal: React.FC<PlanModalProps> = ({
  workspaceId,
  usage,
  canManage,
  onUpdated,
  onClose,
  onNotify,
}) => {
  const { t } = useI18n();
  const [busyTier, setBusyTier] = useState<WorkspacePlanTier | null>(null);
  const [events, setEvents] = useState<BillingEventDto[]>([]);

  useEffect(() => {
    api.listBillingEvents(workspaceId).then(setEvents).catch(() => {});
  }, [workspaceId]);

  const selectPlan = async (tier: WorkspacePlanTier) => {
    setBusyTier(tier);
    try {
      const checkout = await api.createCheckoutSession(workspaceId, tier);
      if (!checkout.simulatedMode && checkout.checkoutUrl.startsWith('http')) {
        window.open(checkout.checkoutUrl, '_blank', 'noopener,noreferrer');
      }
      const [nextUsage, nextEvents] = await Promise.all([
        api.getWorkspaceUsage(workspaceId),
        api.listBillingEvents(workspaceId).catch(() => events),
      ]);
      onUpdated(nextUsage);
      setEvents(nextEvents);
      onNotify(`${tier} plan active`, 'success');
      onClose();
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Failed to update plan', 'error');
    } finally {
      setBusyTier(null);
    }
  };

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal-card" style={{ width: 'min(800px, 100%)' }} onClick={(e) => e.stopPropagation()} data-testid="plan-modal">
        <div className="modal-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
            <Sparkles size={18} color="var(--accent)" />
            <h3>{t('plan.title')}</h3>
          </div>
          <button className="btn btn-ghost btn-icon" onClick={onClose}>
            <X size={16} />
          </button>
        </div>

        <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(165px, 1fr))', gap: 12 }}>
          {PLANS.map((plan) => {
            const isCurrent = usage.planTier === plan.tier;
            return (
              <div
                key={plan.tier}
                style={{
                  border: `1px solid ${isCurrent ? 'var(--accent)' : 'var(--border)'}`,
                  borderRadius: 12,
                  padding: 15,
                  background: isCurrent ? 'var(--accent-soft)' : 'var(--bg-elevated)',
                  display: 'flex',
                  flexDirection: 'column',
                  gap: 9,
                }}
              >
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                  <strong>{plan.tier}</strong>
                  <span className="mono" style={{ fontSize: 13, color: 'var(--accent)' }}>
                    {plan.price}
                  </span>
                </div>
                <div style={{ fontSize: 12, color: 'var(--text-muted)', display: 'flex', flexDirection: 'column', gap: 5 }}>
                  <div>
                    <Check size={12} style={{ marginRight: 5 }} />
                    {t('quota.drawings')}: <strong style={{ color: 'var(--text)' }}>{plan.drawings}</strong>
                  </div>
                  <div>
                    <Check size={12} style={{ marginRight: 5 }} />
                    {t('quota.storage')}: <strong style={{ color: 'var(--text)' }}>{plan.storage}</strong>
                  </div>
                  <div>
                    <Check size={12} style={{ marginRight: 5 }} />
                    {t('quota.members')}: <strong style={{ color: 'var(--text)' }}>{plan.members}</strong>
                  </div>
                  <div>
                    <Check size={12} style={{ marginRight: 5 }} />
                    {t('quota.shares')}: <strong style={{ color: 'var(--text)' }}>{plan.shares}</strong>
                  </div>
                  <div>
                    <Check size={12} style={{ marginRight: 5 }} />
                    AI Copilot: <strong style={{ color: 'var(--accent)' }}>{plan.aiDaily}</strong>
                  </div>
                </div>
                <button
                  className={`btn btn-sm ${isCurrent ? '' : 'btn-primary'}`}
                  style={{ marginTop: 'auto' }}
                  disabled={isCurrent || !canManage || busyTier !== null}
                  onClick={() => void selectPlan(plan.tier)}
                  data-testid={`plan-select-${plan.tier}`}
                >
                  {isCurrent ? t('plan.current') : t('plan.select')}
                </button>
              </div>
            );
          })}
        </div>

        {events.length > 0 && (
          <div style={{ marginTop: 18, paddingTop: 14, borderTop: '1px solid var(--border)' }} data-testid="billing-events-section">
            <div style={{ display: 'flex', alignItems: 'center', gap: 6, fontSize: 13, fontWeight: 700, marginBottom: 8 }}>
              <Receipt size={14} color="var(--accent)" />
              {t('plan.billingHistory')}
            </div>
            <table className="data-table">
              <thead>
                <tr>
                  <th>Date</th>
                  <th>Plan</th>
                  <th>Amount</th>
                  <th>Status</th>
                  <th>Summary</th>
                </tr>
              </thead>
              <tbody>
                {events.slice(0, 6).map((ev) => (
                  <tr key={ev.id} data-testid="billing-event-row">
                    <td className="mono" style={{ fontSize: 11.5 }}>
                      {new Date(ev.createdAtUtc).toLocaleDateString()}
                    </td>
                    <td>
                      <span className="pill pill-accent">{ev.planTier}</span>
                    </td>
                    <td className="mono">${(ev.amountCents / 100).toFixed(2)}</td>
                    <td>
                      <span className="pill pill-success">{ev.status}</span>
                    </td>
                    <td style={{ fontSize: 12 }}>{ev.summary}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>
    </div>
  );
};
