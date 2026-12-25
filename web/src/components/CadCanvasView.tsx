import React, { useEffect, useImperativeHandle, useRef } from 'react';
import { CadCanvasEngine, type EngineCallbacks } from '../engine/cadEngine';

export interface CadCanvasHandle {
  getEngine: () => CadCanvasEngine | null;
}

interface CadCanvasViewProps {
  darkTheme: boolean;
  callbacks: EngineCallbacks;
  onEngineReady?: (engine: CadCanvasEngine) => void;
}

export const CadCanvasView = React.forwardRef<CadCanvasHandle, CadCanvasViewProps>(
  ({ darkTheme, callbacks, onEngineReady }, ref) => {
    const canvasRef = useRef<HTMLCanvasElement | null>(null);
    const engineRef = useRef<CadCanvasEngine | null>(null);
    const callbacksRef = useRef<EngineCallbacks>(callbacks);
    callbacksRef.current = callbacks;

    useImperativeHandle(ref, () => ({
      getEngine: () => engineRef.current,
    }));

    useEffect(() => {
      const canvas = canvasRef.current;
      if (!canvas) return;
      const engine = new CadCanvasEngine(canvas, {
        onSceneChanged: (e, l, d) => callbacksRef.current.onSceneChanged?.(e, l, d),
        onSelectionChanged: (ids) => callbacksRef.current.onSelectionChanged?.(ids),
        onStatusChanged: (st) => callbacksRef.current.onStatusChanged?.(st),
        onCursorWorldMoved: (x, y, tool) => callbacksRef.current.onCursorWorldMoved?.(x, y, tool),
        onRequestTextPlacement: (x, y) => callbacksRef.current.onRequestTextPlacement?.(x, y),
        onRequestCommentPlacement: (x, y) => callbacksRef.current.onRequestCommentPlacement?.(x, y),
        onCommentPinClicked: (id) => callbacksRef.current.onCommentPinClicked?.(id),
        onToolChanged: (tool) => callbacksRef.current.onToolChanged?.(tool),
        onCommandMessage: (msg) => callbacksRef.current.onCommandMessage?.(msg),
        onCommandLog: (entry) => callbacksRef.current.onCommandLog?.(entry),
        onDynamicInputChanged: (st) => callbacksRef.current.onDynamicInputChanged?.(st),
        onContextMenuRequested: (req) => callbacksRef.current.onContextMenuRequested?.(req),
        onOpenLayerManager: () => callbacksRef.current.onOpenLayerManager?.(),
        onOpenArrayModal: () => callbacksRef.current.onOpenArrayModal?.(),
        onOpenBlockLibrary: () => callbacksRef.current.onOpenBlockLibrary?.(),
        onOpenAiPanel: () => callbacksRef.current.onOpenAiPanel?.(),
        onLocalScenePatch: (op, upserted, deleted, layers) =>
          callbacksRef.current.onLocalScenePatch?.(op, upserted, deleted, layers),
      });
      engine.setDarkTheme(darkTheme);
      engineRef.current = engine;
      onEngineReady?.(engine);
      return () => {
        engine.dispose();
        engineRef.current = null;
      };
      // eslint-disable-next-line react-hooks/exhaustive-deps
    }, []);

    useEffect(() => {
      engineRef.current?.setDarkTheme(darkTheme);
    }, [darkTheme]);

    return (
      <div className="canvas-wrap">
        <canvas ref={canvasRef} data-testid="cad-canvas" />
      </div>
    );
  },
);
