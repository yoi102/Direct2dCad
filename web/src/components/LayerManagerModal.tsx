import React, { useEffect, useMemo, useState } from 'react';
import {
  Check,
  Eye,
  EyeOff,
  Filter,
  Focus,
  Layers,
  Lock,
  MousePointerClick,
  Plus,
  Search,
  Snowflake,
  Trash2,
  Unlock,
  X,
} from 'lucide-react';
import { useI18n } from '../i18n/translations';
import type { CadSceneEntityDto, CadSceneLayerDto } from '../types/api';

interface LayerManagerModalProps {
  layers: CadSceneLayerDto[];
  entities: CadSceneEntityDto[];
  activeLayerId: number;
  selectedCount: number;
  isIsolated: boolean;
  canEdit: boolean;
  onSetActive: (layerId: number) => void;
  onAddLayer: (name: string, colorHex: string, lineWeight: number) => void;
  onUpdateLayer: (layerId: number, patch: Partial<CadSceneLayerDto>) => void;
  onRenameLayer: (layerId: number, name: string) => void;
  onDeleteLayer: (layerId: number) => void;
  onIsolateLayer: (layerId: number) => void;
  onUnisolate: () => void;
  onSelectOnLayer: (layerId: number) => void;
  onMoveSelectedToLayer: (layerId: number) => void;
  onClose: () => void;
}

const PALETTE = ['#4ade80', '#38bdf8', '#fbbf24', '#f472b6', '#a78bfa', '#fb7185', '#2dd4bf', '#e2e8f0'];
const WEIGHTS = [0.09, 0.13, 0.18, 0.25, 0.35, 0.5, 0.7, 1.0, 1.4, 2.0];

export const LayerManagerModal: React.FC<LayerManagerModalProps> = ({
  layers,
  entities,
  activeLayerId,
  selectedCount,
  isIsolated,
  canEdit,
  onSetActive,
  onAddLayer,
  onUpdateLayer,
  onRenameLayer,
  onDeleteLayer,
  onIsolateLayer,
  onUnisolate,
  onSelectOnLayer,
  onMoveSelectedToLayer,
  onClose,
}) => {
  const { t } = useI18n();
  const [search, setSearch] = useState('');
  const [newName, setNewName] = useState('');
  const [newColor, setNewColor] = useState(PALETTE[layers.length % PALETTE.length]);
  const [newWeight, setNewWeight] = useState(0.25);
  const [editingId, setEditingId] = useState<number | null>(null);
  const [editingName, setEditingName] = useState('');

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onClose();
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [onClose]);

  const countsByLayer = useMemo(() => {
    const map = new Map<number, number>();
    for (const e of entities) map.set(e.layerId, (map.get(e.layerId) ?? 0) + 1);
    return map;
  }, [entities]);

  const filtered = useMemo(() => {
    const q = search.trim().toLowerCase();
    if (!q) return layers;
    return layers.filter((l) => l.name.toLowerCase().includes(q));
  }, [layers, search]);

  const defaultLayerId = layers[0]?.id ?? 1;

  const handleCreate = (e: React.FormEvent) => {
    e.preventDefault();
    if (!canEdit) return;
    const name = newName.trim() || `Layer-${layers.length + 1}`;
    onAddLayer(name, newColor, newWeight);
    setNewName('');
    setNewColor(PALETTE[(layers.length + 1) % PALETTE.length]);
  };

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div
        className="modal-card"
        style={{ width: 'min(920px, 100%)' }}
        onClick={(e) => e.stopPropagation()}
        data-testid="layer-manager-modal"
      >
        <div className="modal-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
            <Layers size={18} color="var(--accent)" />
            <h3>
              {t('layers.managerTitle')} ({layers.length})
            </h3>
            {isIsolated && (
              <button className="btn btn-sm btn-primary" onClick={onUnisolate} data-testid="layer-unisolate-btn">
                <Filter size={12} />
                {t('layers.unisolate')}
              </button>
            )}
          </div>
          <button className="btn btn-ghost btn-icon" onClick={onClose} data-testid="layer-manager-close">
            <X size={16} />
          </button>
        </div>

        {/* Create Layer + Search Bar */}
        <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', marginBottom: 14, alignItems: 'center' }}>
          {canEdit && (
            <form onSubmit={handleCreate} style={{ display: 'flex', gap: 8, flex: '1 1 380px', alignItems: 'center' }}>
              <input
                className="input"
                style={{ padding: '7px 10px', fontSize: 12.5 }}
                placeholder={t('layers.newNamePlaceholder')}
                value={newName}
                onChange={(e) => setNewName(e.target.value)}
                data-testid="layer-new-name"
              />
              <input
                type="color"
                value={newColor}
                onChange={(e) => setNewColor(e.target.value)}
                style={{ width: 34, height: 32, border: '1px solid var(--border)', borderRadius: 6, background: 'none', padding: 2, cursor: 'pointer' }}
              />
              <select
                className="select mono"
                style={{ width: 92, padding: '6px 8px', fontSize: 12 }}
                value={newWeight}
                onChange={(e) => setNewWeight(Number(e.target.value))}
              >
                {WEIGHTS.map((w) => (
                  <option key={w} value={w}>
                    {w.toFixed(2)}mm
                  </option>
                ))}
              </select>
              <button className="btn btn-primary btn-sm" type="submit" data-testid="layer-create-btn">
                <Plus size={14} />
                {t('layers.create')}
              </button>
            </form>
          )}
          <div style={{ position: 'relative', width: 200 }}>
            <Search size={13} style={{ position: 'absolute', left: 9, top: 9, color: 'var(--text-dim)' }} />
            <input
              className="input"
              style={{ padding: '6px 10px 6px 28px', fontSize: 12 }}
              placeholder={t('layers.filter')}
              value={search}
              onChange={(e) => setSearch(e.target.value)}
            />
          </div>
        </div>

        {/* Layer Properties Table */}
        <div style={{ maxHeight: 420, overflowY: 'auto' }}>
          <table className="data-table">
            <thead>
              <tr>
                <th style={{ width: 42 }}>{t('layers.colCurrent')}</th>
                <th>{t('layers.colName')}</th>
                <th style={{ width: 42 }}>{t('layers.colOn')}</th>
                <th style={{ width: 56 }}>{t('layers.colFreeze')}</th>
                <th style={{ width: 46 }}>{t('layers.colLock')}</th>
                <th style={{ width: 56 }}>{t('layers.colColor')}</th>
                <th style={{ width: 94 }}>{t('layers.colWeight')}</th>
                <th style={{ width: 62 }}>{t('layers.colCount')}</th>
                <th style={{ textAlign: 'right' }}>{t('layers.colActions')}</th>
              </tr>
            </thead>
            <tbody>
              {filtered.map((layer) => {
                const isCurrent = layer.id === activeLayerId;
                const isDefault = layer.id === defaultLayerId;
                const count = countsByLayer.get(layer.id) ?? 0;
                return (
                  <tr key={layer.id} data-testid={`layer-mgr-row-${layer.id}`}>
                    <td>
                      <button
                        className={`btn btn-icon ${isCurrent ? 'btn-primary' : 'btn-ghost'}`}
                        style={{ width: 26, height: 26 }}
                        onClick={() => onSetActive(layer.id)}
                        title={t('layers.setCurrent')}
                      >
                        {isCurrent ? <Check size={13} /> : <span style={{ width: 8, height: 8, borderRadius: '50%', border: '1px solid var(--text-dim)' }} />}
                      </button>
                    </td>
                    <td>
                      {editingId === layer.id ? (
                        <form
                          onSubmit={(e) => {
                            e.preventDefault();
                            if (editingName.trim()) onRenameLayer(layer.id, editingName.trim());
                            setEditingId(null);
                          }}
                          style={{ display: 'flex', gap: 6 }}
                        >
                          <input
                            className="input"
                            autoFocus
                            style={{ padding: '4px 8px', fontSize: 12.5 }}
                            value={editingName}
                            onChange={(e) => setEditingName(e.target.value)}
                            onBlur={() => {
                              if (editingName.trim()) onRenameLayer(layer.id, editingName.trim());
                              setEditingId(null);
                            }}
                            data-testid="layer-rename-input"
                          />
                        </form>
                      ) : (
                        <div
                          style={{ display: 'flex', alignItems: 'center', gap: 6, cursor: canEdit ? 'text' : 'default' }}
                          onDoubleClick={() => {
                            if (!canEdit) return;
                            setEditingId(layer.id);
                            setEditingName(layer.name);
                          }}
                        >
                          <strong>{layer.name}</strong>
                          {isDefault && <span className="pill" style={{ fontSize: 10 }}>Default</span>}
                        </div>
                      )}
                    </td>
                    <td>
                      <button
                        className="btn btn-ghost btn-icon"
                        style={{ width: 26, height: 26 }}
                        onClick={() => onUpdateLayer(layer.id, { isVisible: !layer.isVisible })}
                        title={t('layers.colOn')}
                      >
                        {layer.isVisible ? <Eye size={14} color="var(--accent)" /> : <EyeOff size={14} color="var(--text-dim)" />}
                      </button>
                    </td>
                    <td>
                      <button
                        className="btn btn-ghost btn-icon"
                        style={{
                          width: 26,
                          height: 26,
                          background: layer.isFrozen ? 'var(--accent-soft)' : undefined,
                        }}
                        disabled={!canEdit}
                        onClick={() => onUpdateLayer(layer.id, { isFrozen: !layer.isFrozen })}
                        title={t('layers.colFreeze')}
                        data-testid={`layer-freeze-${layer.id}`}
                      >
                        <Snowflake size={13} color={layer.isFrozen ? 'var(--accent)' : undefined} opacity={layer.isFrozen ? 1 : 0.4} />
                      </button>
                    </td>
                    <td>
                      <button
                        className="btn btn-ghost btn-icon"
                        style={{ width: 26, height: 26 }}
                        disabled={!canEdit}
                        onClick={() => onUpdateLayer(layer.id, { isLocked: !layer.isLocked })}
                        title={t('layers.colLock')}
                      >
                        {layer.isLocked ? <Lock size={13} color="var(--warning)" /> : <Unlock size={13} opacity={0.45} />}
                      </button>
                    </td>
                    <td>
                      <input
                        type="color"
                        disabled={!canEdit}
                        value={layer.colorHex}
                        onChange={(e) => onUpdateLayer(layer.id, { colorHex: e.target.value })}
                        style={{ width: 24, height: 22, border: 'none', padding: 0, background: 'none', cursor: 'pointer' }}
                      />
                    </td>
                    <td>
                      <select
                        className="select mono"
                        disabled={!canEdit}
                        style={{ padding: '3px 6px', fontSize: 11.5 }}
                        value={WEIGHTS.reduce((prev, curr) => (Math.abs(curr - layer.lineWeight) < Math.abs(prev - layer.lineWeight) ? curr : prev))}
                        onChange={(e) => onUpdateLayer(layer.id, { lineWeight: Number(e.target.value) })}
                      >
                        {WEIGHTS.map((w) => (
                          <option key={w} value={w}>
                            {w.toFixed(2)}
                          </option>
                        ))}
                      </select>
                    </td>
                    <td className="mono" style={{ fontSize: 12 }}>
                      {count}
                    </td>
                    <td style={{ textAlign: 'right', whiteSpace: 'nowrap' }}>
                      <div style={{ display: 'inline-flex', gap: 4 }}>
                        <button
                          className="btn btn-sm"
                          onClick={() => onIsolateLayer(layer.id)}
                          title={t('layers.isolate')}
                          data-testid={`layer-isolate-${layer.id}`}
                        >
                          <Focus size={12} />
                        </button>
                        <button
                          className="btn btn-sm"
                          disabled={count === 0}
                          onClick={() => {
                            onSelectOnLayer(layer.id);
                            onClose();
                          }}
                          title={t('layers.selectAllOnLayer')}
                        >
                          <MousePointerClick size={12} />
                        </button>
                        {canEdit && selectedCount > 0 && (
                          <button
                            className="btn btn-sm"
                            onClick={() => onMoveSelectedToLayer(layer.id)}
                            title={t('layers.moveSelectedHere')}
                          >
                            Move ({selectedCount})
                          </button>
                        )}
                        {canEdit && !isDefault && (
                          <button
                            className="btn btn-danger btn-sm"
                            onClick={() => onDeleteLayer(layer.id)}
                            title={t('dash.delete')}
                            data-testid={`layer-delete-${layer.id}`}
                          >
                            <Trash2 size={12} />
                          </button>
                        )}
                      </div>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      </div>
    </div>
  );
};
