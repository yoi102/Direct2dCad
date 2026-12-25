import React, { useEffect, useRef, useState } from 'react';
import type { DynamicInputState } from '../engine/cadEngine';

interface DynamicInputOverlayProps {
  state: DynamicInputState | null;
  enabled: boolean;
  onCommit: (primary: number, secondary?: number) => void;
  onCancel: () => void;
}

/**
 * AutoCAD-style floating Dynamic Input HUD (DYN / F12) tracking the CAD crosshair.
 * Typing digits directly on the canvas immediately starts editing the active field;
 * Tab toggles between primary (Length/Width/X) and secondary (Angle/Height/Y); Enter commits.
 */
export const DynamicInputOverlay: React.FC<DynamicInputOverlayProps> = ({
  state,
  enabled,
  onCommit,
  onCancel,
}) => {
  const [activeField, setActiveField] = useState<'primary' | 'secondary'>('primary');
  const [editing, setEditing] = useState(false);
  const [primaryText, setPrimaryText] = useState('');
  const [secondaryText, setSecondaryText] = useState('');
  const primaryRef = useRef<HTMLInputElement | null>(null);
  const secondaryRef = useRef<HTMLInputElement | null>(null);
  const stateRef = useRef(state);
  stateRef.current = state;
  const editingRef = useRef(editing);
  editingRef.current = editing;
  const activeFieldRef = useRef(activeField);
  activeFieldRef.current = activeField;

  // Reset editing state when tool/mode changes
  useEffect(() => {
    setEditing(false);
    setActiveField('primary');
    setPrimaryText('');
    setSecondaryText('');
  }, [state?.tool, state?.mode]);

  // Global digit capture: typing a number while drafting focuses Dynamic Input directly!
  useEffect(() => {
    if (!enabled) return;
    const onKeyDown = (e: KeyboardEvent) => {
      const s = stateRef.current;
      if (!s || !s.visible) return;
      const target = e.target as HTMLElement | null;
      if (target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.tagName === 'SELECT')) {
        return;
      }
      if (e.ctrlKey || e.metaKey || e.altKey) return;

      if (/^[0-9.-]$/.test(e.key)) {
        e.preventDefault();
        if (!editingRef.current) {
          editingRef.current = true;
          activeFieldRef.current = 'primary';
          setEditing(true);
          setActiveField('primary');
          setPrimaryText(e.key);
          setSecondaryText('');
          if (primaryRef.current) {
            primaryRef.current.value = e.key;
            primaryRef.current.focus();
            primaryRef.current.setSelectionRange(e.key.length, e.key.length);
          }
        } else if (activeFieldRef.current === 'primary') {
          setPrimaryText((prev) => {
            const next = prev + e.key;
            if (primaryRef.current) {
              primaryRef.current.value = next;
              primaryRef.current.focus();
              primaryRef.current.setSelectionRange(next.length, next.length);
            }
            return next;
          });
        } else {
          setSecondaryText((prev) => {
            const next = prev + e.key;
            if (secondaryRef.current) {
              secondaryRef.current.value = next;
              secondaryRef.current.focus();
              secondaryRef.current.setSelectionRange(next.length, next.length);
            }
            return next;
          });
        }
      } else if (e.key === 'Tab' && s.secondaryLabel) {
        e.preventDefault();
        editingRef.current = true;
        activeFieldRef.current = 'secondary';
        setEditing(true);
        setActiveField('secondary');
        setPrimaryText((prev) => (prev.trim() ? prev : s.primaryValue));
        setSecondaryText('');
        if (secondaryRef.current) {
          secondaryRef.current.value = '';
          secondaryRef.current.focus();
        }
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [enabled]);

  if (!enabled || !state || !state.visible) return null;

  const hasSecondary = Boolean(state.secondaryLabel);

  const submitValues = () => {
    const pRaw = editing && primaryText.trim() !== '' ? primaryText.trim() : state.primaryValue;
    const pVal = Number(pRaw);
    if (!Number.isFinite(pVal)) {
      setEditing(false);
      return;
    }
    let sVal: number | undefined;
    if (hasSecondary) {
      const sRaw = editing && secondaryText.trim() !== '' ? secondaryText.trim() : state.secondaryValue;
      const parsed = Number(sRaw);
      if (Number.isFinite(parsed)) sVal = parsed;
    }
    setEditing(false);
    setActiveField('primary');
    setPrimaryText('');
    setSecondaryText('');
    onCommit(pVal, sVal);
  };

  const handleFieldKeyDown = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (e.key === 'Enter') {
      e.preventDefault();
      e.stopPropagation();
      submitValues();
    } else if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      setEditing(false);
      setPrimaryText('');
      setSecondaryText('');
      onCancel();
    } else if (e.key === 'Tab' && hasSecondary) {
      e.preventDefault();
      e.stopPropagation();
      if (activeField === 'primary') {
        if (!primaryText.trim()) setPrimaryText(state.primaryValue);
        activeFieldRef.current = 'secondary';
        setActiveField('secondary');
        if (secondaryRef.current) {
          const val = secondaryText || state.secondaryValue || '';
          secondaryRef.current.value = val;
          secondaryRef.current.focus();
          secondaryRef.current.select();
        }
      } else {
        if (!secondaryText.trim() && state.secondaryValue) setSecondaryText(state.secondaryValue);
        activeFieldRef.current = 'primary';
        setActiveField('primary');
        if (primaryRef.current) {
          const val = primaryText || state.primaryValue;
          primaryRef.current.value = val;
          primaryRef.current.focus();
          primaryRef.current.select();
        }
      }
    }
  };

  const left = Math.max(10, state.screenX + 18);
  const top = Math.max(10, state.screenY + 18);

  return (
    <div
      className="dyn-input-hud"
      style={{ transform: `translate3d(${left}px, ${top}px, 0)` }}
      data-testid="dynamic-input-hud"
    >
      <div className="dyn-prompt">{state.prompt}</div>
      <div className="dyn-fields">
        <label className={`dyn-box ${activeField === 'primary' ? 'active' : ''}`}>
          <span className="dyn-label">{state.primaryLabel}</span>
          <input
            ref={primaryRef}
            className="dyn-field-input mono"
            value={editing ? primaryText : state.primaryValue}
            onFocus={() => {
              setActiveField('primary');
              activeFieldRef.current = 'primary';
              if (!editingRef.current) {
                editingRef.current = true;
                setEditing(true);
                setPrimaryText(state.primaryValue);
              }
            }}
            onChange={(e) => {
              editingRef.current = true;
              setEditing(true);
              setPrimaryText(e.target.value);
            }}
            onKeyDown={handleFieldKeyDown}
            data-testid="dyn-primary-input"
          />
        </label>

        {hasSecondary && (
          <label className={`dyn-box ${activeField === 'secondary' ? 'active' : ''}`}>
            <span className="dyn-label">{state.secondaryLabel}</span>
            <input
              ref={secondaryRef}
              className="dyn-field-input mono"
              value={editing ? secondaryText : (state.secondaryValue ?? '')}
              onFocus={() => {
                setActiveField('secondary');
                activeFieldRef.current = 'secondary';
                if (!editingRef.current && state.secondaryValue) {
                  editingRef.current = true;
                  setEditing(true);
                  setSecondaryText(state.secondaryValue);
                }
              }}
              onChange={(e) => {
                editingRef.current = true;
                setEditing(true);
                setSecondaryText(e.target.value);
              }}
              onKeyDown={handleFieldKeyDown}
              data-testid="dyn-secondary-input"
            />
          </label>
        )}
      </div>
    </div>
  );
};
