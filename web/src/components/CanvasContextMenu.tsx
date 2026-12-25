import React, { useEffect, useLayoutEffect, useRef, useState } from 'react';
import {
  ArrowDownToLine,
  ArrowUpToLine,
  Bot,
  Box,
  Check,
  ClipboardPaste,
  Copy,
  Expand,
  FlipHorizontal2,
  Focus,
  Grid,
  Hash,
  Layers,
  Maximize2,
  MessageSquarePlus,
  Minus,
  Move,
  Paintbrush,
  Redo2,
  Repeat,
  RotateCw,
  Scissors,
  SlidersHorizontal,
  Sparkles,
  Spline,
  Square,
  Trash2,
  Undo2,
  Ungroup,
  Link,
  X,
} from 'lucide-react';
import type { CanvasContextMenuRequest } from '../engine/cadEngine';
import { useI18n } from '../i18n/translations';

interface CanvasContextMenuProps {
  request: CanvasContextMenuRequest | null;
  canEdit: boolean;
  canUndo: boolean;
  canRedo: boolean;
  hasClipboard?: boolean;
  onClose: () => void;
  onAction: (action: string) => void;
}

interface MenuItem {
  id: string;
  label: string;
  shortcut?: string;
  icon?: React.ReactNode;
  danger?: boolean;
  disabled?: boolean;
  dividerBefore?: boolean;
}

export const CanvasContextMenu: React.FC<CanvasContextMenuProps> = ({
  request,
  canEdit,
  canUndo,
  canRedo,
  hasClipboard,
  onClose,
  onAction,
}) => {
  const { t } = useI18n();
  const menuRef = useRef<HTMLDivElement | null>(null);
  const [pos, setPos] = useState({ left: 0, top: 0 });

  useLayoutEffect(() => {
    if (!request) return;
    const width = menuRef.current?.offsetWidth ?? 230;
    const height = menuRef.current?.offsetHeight ?? 360;
    const left = Math.min(request.clientX, window.innerWidth - width - 10);
    const top = Math.min(request.clientY, window.innerHeight - height - 10);
    setPos({ left: Math.max(8, left), top: Math.max(8, top) });
  }, [request]);

  useEffect(() => {
    if (!request) return;
    const handleOutside = (e: MouseEvent) => {
      if (menuRef.current && !menuRef.current.contains(e.target as Node)) onClose();
    };
    const handleKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onClose();
    };
    window.addEventListener('mousedown', handleOutside);
    window.addEventListener('keydown', handleKey);
    return () => {
      window.removeEventListener('mousedown', handleOutside);
      window.removeEventListener('keydown', handleKey);
    };
  }, [request, onClose]);

  if (!request) return null;

  const items: MenuItem[] = [];

  if (request.isDrafting) {
    items.push({ id: 'finish', label: t('ctx.confirm'), shortcut: 'Enter', icon: <Check size={14} /> });
    if (request.tool === 'polyline') {
      items.push({ id: 'close-polyline', label: t('ctx.closePolyline'), shortcut: 'C', icon: <Square size={14} /> });
    }
    items.push({ id: 'undo-point', label: t('ctx.undoPoint'), icon: <Undo2 size={14} /> });
    items.push({ id: 'cancel', label: t('ctx.cancel'), shortcut: 'Esc', icon: <X size={14} />, dividerBefore: true });
  } else if (request.selectedCount > 0) {
    if (canEdit) {
      items.push(
        { id: 'move', label: t('tool.move'), shortcut: 'M', icon: <Move size={14} /> },
        { id: 'copy', label: t('tool.copy'), shortcut: 'CO', icon: <Copy size={14} /> },
        { id: 'rotate', label: t('tool.rotate'), shortcut: 'RO', icon: <RotateCw size={14} /> },
        { id: 'mirror', label: t('tool.mirror'), shortcut: 'MI', icon: <FlipHorizontal2 size={14} /> },
        { id: 'scale', label: t('tool.scale'), shortcut: 'SC', icon: <Expand size={14} /> },
        { id: 'offset', label: t('tool.offset'), shortcut: 'O', icon: <Layers size={14} /> },
        { id: 'array', label: t('tool.array'), shortcut: 'AR', icon: <Grid size={14} /> },
        { id: 'clipboard-copy', label: t('ctx.copyClip'), shortcut: 'Ctrl+C', icon: <Copy size={14} />, dividerBefore: true },
        { id: 'clipboard-cut', label: t('ctx.cutClip'), shortcut: 'Ctrl+X', icon: <Scissors size={14} /> },
        { id: 'duplicate', label: t('ctx.duplicate'), shortcut: 'Ctrl+D', icon: <Copy size={14} /> },
        { id: 'create-block', label: t('blocks.create'), shortcut: 'B', icon: <Box size={14} /> },
        { id: 'bring-front', label: t('ctx.bringFront'), icon: <ArrowUpToLine size={14} /> },
        { id: 'send-back', label: t('ctx.sendBack'), icon: <ArrowDownToLine size={14} /> },
      );
      if (request.canExplode) {
        items.push({ id: 'explode', label: t('tool.explode'), shortcut: 'X', icon: <Ungroup size={14} /> });
      }
      if (request.canJoin) {
        items.push({ id: 'join', label: t('tool.join'), shortcut: 'J', icon: <Link size={14} /> });
      }
      items.push(
        { id: 'matchprop', label: t('tool.matchprop'), shortcut: 'MA', icon: <Paintbrush size={14} /> },
        { id: 'move-active-layer', label: t('ctx.moveToCurrentLayer'), icon: <Layers size={14} />, dividerBefore: true },
      );
    }
    items.push(
      {
        id: request.isLayerIsolated ? 'unisolate-layer' : 'isolate-layer',
        label: request.isLayerIsolated ? t('layers.unisolate') : t('layers.isolate'),
        shortcut: request.isLayerIsolated ? 'LU' : 'LI',
        icon: <Focus size={14} />,
      },
      { id: 'zoom-selected', label: t('ctx.zoomSelected'), icon: <Maximize2 size={14} /> },
      { id: 'inspect', label: t('editor.inspector'), icon: <SlidersHorizontal size={14} /> },
    );
    if (canEdit) {
      items.push({ id: 'delete', label: t('dash.delete'), shortcut: 'Del', icon: <Trash2 size={14} />, danger: true, dividerBefore: true });
    }
  } else {
    if (request.lastCommand && canEdit) {
      items.push({
        id: 'repeat',
        label: `${t('ctx.repeat')} ${request.lastCommand}`,
        shortcut: 'Enter',
        icon: <Repeat size={14} />,
      });
    }
    if (canEdit) {
      items.push(
        { id: 'tool-line', label: t('tool.line'), shortcut: 'L', icon: <Minus size={14} />, dividerBefore: Boolean(request.lastCommand) },
        { id: 'tool-polyline', label: t('tool.polyline'), shortcut: 'PL', icon: <Spline size={14} /> },
        { id: 'tool-rectangle', label: t('tool.rectangle'), shortcut: 'REC', icon: <Square size={14} /> },
        { id: 'tool-hatch', label: t('tool.hatch'), shortcut: 'H', icon: <Hash size={14} /> },
        { id: 'tool-trim', label: t('tool.trim'), shortcut: 'TR', icon: <Scissors size={14} /> },
      );
      if (hasClipboard) {
        items.push({ id: 'clipboard-paste', label: t('ctx.pasteClip'), shortcut: 'Ctrl+V', icon: <ClipboardPaste size={14} />, dividerBefore: true });
      }
    }
    items.push(
      { id: 'select-all', label: t('ctx.selectAll'), shortcut: 'Ctrl+A', icon: <Sparkles size={14} />, dividerBefore: true },
      { id: 'zoom-fit', label: t('editor.fit'), shortcut: 'FIT', icon: <Maximize2 size={14} /> },
      { id: 'layer-manager', label: t('layers.managerTitle'), shortcut: 'LA', icon: <Layers size={14} /> },
      { id: 'block-library', label: t('blocks.title'), shortcut: 'IN', icon: <Box size={14} /> },
      { id: 'open-ai', label: t('ai.title'), shortcut: 'AI', icon: <Bot size={14} /> },
      { id: 'add-comment-here', label: t('ctx.commentHere'), icon: <MessageSquarePlus size={14} /> },
    );
    if (request.isLayerIsolated) {
      items.push({ id: 'unisolate-layer', label: t('layers.unisolate'), shortcut: 'LU', icon: <Focus size={14} /> });
    }
    if (canEdit) {
      items.push(
        { id: 'undo', label: 'Undo', shortcut: 'Ctrl+Z', icon: <Undo2 size={14} />, disabled: !canUndo, dividerBefore: true },
        { id: 'redo', label: 'Redo', shortcut: 'Ctrl+Y', icon: <Redo2 size={14} />, disabled: !canRedo },
      );
    }
  }

  return (
    <div
      ref={menuRef}
      className="ctx-menu"
      style={{ left: pos.left, top: pos.top }}
      onContextMenu={(e) => e.preventDefault()}
      data-testid="cad-context-menu"
    >
      {items.map((item) => (
        <React.Fragment key={item.id}>
          {item.dividerBefore && <div className="ctx-divider" />}
          <button
            type="button"
            className={`ctx-item ${item.danger ? 'danger' : ''}`}
            disabled={item.disabled}
            onClick={() => {
              onAction(item.id);
              onClose();
            }}
            data-testid={`ctx-item-${item.id}`}
          >
            <span className="ctx-item-left">
              {item.icon}
              <span>{item.label}</span>
            </span>
            {item.shortcut && <span className="ctx-shortcut mono">{item.shortcut}</span>}
          </button>
        </React.Fragment>
      ))}
    </div>
  );
};
