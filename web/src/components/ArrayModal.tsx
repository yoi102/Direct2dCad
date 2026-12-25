import React, { useEffect, useState } from 'react';
import { Grid, RotateCw, X } from 'lucide-react';
import { useI18n } from '../i18n/translations';

interface ArrayModalProps {
  selectedCount: number;
  onApplyRectangular: (rows: number, cols: number, spacingX: number, spacingY: number) => void;
  onApplyPolar: (cx: number, cy: number, count: number, totalAngleDeg: number, rotateItems: boolean) => void;
  onClose: () => void;
}

export const ArrayModal: React.FC<ArrayModalProps> = ({
  selectedCount,
  onApplyRectangular,
  onApplyPolar,
  onClose,
}) => {
  const { t } = useI18n();
  const [mode, setMode] = useState<'rect' | 'polar'>('rect');
  const [rows, setRows] = useState(2);
  const [cols, setCols] = useState(3);
  const [spacingX, setSpacingX] = useState(50);
  const [spacingY, setSpacingY] = useState(50);

  const [cx, setCx] = useState(0);
  const [cy, setCy] = useState(0);
  const [count, setCount] = useState(6);
  const [totalAngle, setTotalAngle] = useState(360);
  const [rotateItems, setRotateItems] = useState(true);

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onClose();
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [onClose]);

  const handleSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    if (mode === 'rect') {
      onApplyRectangular(rows, cols, spacingX, spacingY);
    } else {
      onApplyPolar(cx, cy, count, totalAngle, rotateItems);
    }
    onClose();
  };

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal-card" style={{ width: 420 }} onClick={(e) => e.stopPropagation()} data-testid="array-modal">
        <div className="modal-header">
          <h3>
            {t('tool.array')} ({selectedCount})
          </h3>
          <button className="btn btn-ghost btn-icon" onClick={onClose}>
            <X size={16} />
          </button>
        </div>

        <div className="auth-tabs" style={{ marginBottom: 14 }}>
          <button type="button" className={`auth-tab ${mode === 'rect' ? 'active' : ''}`} onClick={() => setMode('rect')}>
            <Grid size={13} style={{ marginRight: 5, verticalAlign: -2 }} />
            {t('array.rectangular')}
          </button>
          <button type="button" className={`auth-tab ${mode === 'polar' ? 'active' : ''}`} onClick={() => setMode('polar')}>
            <RotateCw size={13} style={{ marginRight: 5, verticalAlign: -2 }} />
            {t('array.polar')}
          </button>
        </div>

        <form onSubmit={handleSubmit}>
          {mode === 'rect' ? (
            <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 10 }}>
              <div className="field">
                <label>{t('array.rows')}</label>
                <input className="input mono" type="number" min={1} max={50} value={rows} onChange={(e) => setRows(Number(e.target.value) || 1)} data-testid="array-rows" />
              </div>
              <div className="field">
                <label>{t('array.cols')}</label>
                <input className="input mono" type="number" min={1} max={50} value={cols} onChange={(e) => setCols(Number(e.target.value) || 1)} data-testid="array-cols" />
              </div>
              <div className="field">
                <label>{t('array.spacingX')}</label>
                <input className="input mono" type="number" step="1" value={spacingX} onChange={(e) => setSpacingX(Number(e.target.value) || 0)} />
              </div>
              <div className="field">
                <label>{t('array.spacingY')}</label>
                <input className="input mono" type="number" step="1" value={spacingY} onChange={(e) => setSpacingY(Number(e.target.value) || 0)} />
              </div>
            </div>
          ) : (
            <>
              <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 10 }}>
                <div className="field">
                  <label>Center X</label>
                  <input className="input mono" type="number" step="1" value={cx} onChange={(e) => setCx(Number(e.target.value) || 0)} />
                </div>
                <div className="field">
                  <label>Center Y</label>
                  <input className="input mono" type="number" step="1" value={cy} onChange={(e) => setCy(Number(e.target.value) || 0)} />
                </div>
                <div className="field">
                  <label>{t('array.items')}</label>
                  <input className="input mono" type="number" min={2} max={120} value={count} onChange={(e) => setCount(Number(e.target.value) || 2)} />
                </div>
                <div className="field">
                  <label>{t('array.angleDeg')}</label>
                  <input className="input mono" type="number" step="15" value={totalAngle} onChange={(e) => setTotalAngle(Number(e.target.value) || 360)} />
                </div>
              </div>
              <label style={{ display: 'flex', alignItems: 'center', gap: 8, fontSize: 12.5, marginBottom: 14 }}>
                <input type="checkbox" checked={rotateItems} onChange={(e) => setRotateItems(e.target.checked)} />
                {t('array.rotateItems')}
              </label>
            </>
          )}

          <div style={{ display: 'flex', justifyContent: 'flex-end', gap: 8 }}>
            <button type="button" className="btn" onClick={onClose}>
              {t('dash.cancel')}
            </button>
            <button type="submit" className="btn btn-primary" data-testid="array-apply-btn">
              {t('editor.confirm')}
            </button>
          </div>
        </form>
      </div>
    </div>
  );
};
