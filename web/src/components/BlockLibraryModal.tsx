import React, { useState } from 'react';
import { Box, Plus, Trash2, X } from 'lucide-react';
import type { CadBlockDef } from '../engine/cadEngine';
import { useI18n } from '../i18n/translations';

interface BlockLibraryModalProps {
  blocks: CadBlockDef[];
  selectedCount: number;
  canEdit: boolean;
  onCreateBlock: (name: string) => void;
  onInsertBlock: (name: string, x: number, y: number, scale: number, rotationDeg: number) => void;
  onDeleteBlock: (name: string) => void;
  onClose: () => void;
}

export const BlockLibraryModal: React.FC<BlockLibraryModalProps> = ({
  blocks,
  selectedCount,
  canEdit,
  onCreateBlock,
  onInsertBlock,
  onDeleteBlock,
  onClose,
}) => {
  const { t } = useI18n();
  const [name, setName] = useState('');
  const [insertX, setInsertX] = useState(120);
  const [insertY, setInsertY] = useState(0);
  const [scale, setScale] = useState(1);
  const [rotation, setRotation] = useState(0);

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal-card" style={{ width: 'min(540px, 100%)' }} onClick={(e) => e.stopPropagation()} data-testid="block-library-modal">
        <div className="modal-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
            <Box size={18} color="var(--accent)" />
            <h3>{t('blocks.title')}</h3>
          </div>
          <button className="btn btn-ghost btn-icon" onClick={onClose}>
            <X size={16} />
          </button>
        </div>

        {canEdit && (
          <form
            onSubmit={(e) => {
              e.preventDefault();
              if (!name.trim() || selectedCount === 0) return;
              onCreateBlock(name.trim());
              setName('');
            }}
            style={{ display: 'flex', gap: 8, marginBottom: 16 }}
          >
            <input
              className="input"
              style={{ flex: 1 }}
              value={name}
              onChange={(e) => setName(e.target.value)}
              placeholder={selectedCount > 0 ? t('blocks.namePlaceholder') : t('blocks.selectFirst')}
              disabled={selectedCount === 0}
              data-testid="block-name-input"
            />
            <button
              className="btn btn-primary"
              type="submit"
              disabled={!name.trim() || selectedCount === 0}
              data-testid="block-create-btn"
            >
              <Plus size={14} />
              {t('blocks.saveSelection')} ({selectedCount})
            </button>
          </form>
        )}

        <div style={{ display: 'grid', gridTemplateColumns: 'repeat(4, 1fr)', gap: 8, marginBottom: 14 }}>
          <div className="field" style={{ marginBottom: 0 }}>
            <label>Insert X</label>
            <input className="input mono" type="number" value={insertX} onChange={(e) => setInsertX(Number(e.target.value) || 0)} />
          </div>
          <div className="field" style={{ marginBottom: 0 }}>
            <label>Insert Y</label>
            <input className="input mono" type="number" value={insertY} onChange={(e) => setInsertY(Number(e.target.value) || 0)} />
          </div>
          <div className="field" style={{ marginBottom: 0 }}>
            <label>Scale</label>
            <input className="input mono" type="number" step="0.1" min="0.05" value={scale} onChange={(e) => setScale(Number(e.target.value) || 1)} />
          </div>
          <div className="field" style={{ marginBottom: 0 }}>
            <label>Rot (°)</label>
            <input className="input mono" type="number" step="15" value={rotation} onChange={(e) => setRotation(Number(e.target.value) || 0)} />
          </div>
        </div>

        <div style={{ display: 'flex', flexDirection: 'column', gap: 8, maxHeight: 280, overflowY: 'auto' }}>
          {blocks.length === 0 ? (
            <div style={{ fontSize: 12.5, color: 'var(--text-muted)', textAlign: 'center', padding: 20 }}>
              {t('blocks.empty')}
            </div>
          ) : (
            blocks.map((blk) => (
              <div
                key={blk.name}
                data-testid="block-row"
                style={{
                  border: '1px solid var(--border)',
                  borderRadius: 10,
                  padding: '10px 12px',
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'space-between',
                  gap: 10,
                }}
              >
                <div>
                  <strong style={{ fontSize: 13 }}>{blk.name}</strong>
                  <div className="mono" style={{ fontSize: 11, color: 'var(--text-muted)' }}>
                    {blk.entities.length} {t('dash.entities')}
                  </div>
                </div>
                <div style={{ display: 'flex', gap: 6 }}>
                  {canEdit && (
                    <button
                      type="button"
                      className="btn btn-primary btn-sm"
                      onClick={() => {
                        onInsertBlock(blk.name, insertX, insertY, scale, rotation);
                        onClose();
                      }}
                      data-testid="block-insert-btn"
                    >
                      {t('blocks.insert')}
                    </button>
                  )}
                  <button
                    type="button"
                    className="btn btn-danger btn-sm"
                    onClick={() => onDeleteBlock(blk.name)}
                    data-testid="block-delete-btn"
                  >
                    <Trash2 size={12} />
                  </button>
                </div>
              </div>
            ))
          )}
        </div>
      </div>
    </div>
  );
};
