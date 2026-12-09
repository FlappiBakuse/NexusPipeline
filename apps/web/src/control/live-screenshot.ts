import { ControlFailure, objectValue, stringValue, type ControlClient } from './client';
import type { ImageLease, MediaPool } from './media-pool';

export interface LiveScreenshotKey { runId: string; attemptId: string }
export type ScreenshotState = 'waiting_run' | 'waiting_for_game' | 'window_not_ready' | 'emulator_not_ready' | 'unavailable';
export type LiveScreenshot =
  | { state: ScreenshotState }
  | { state: 'ready'; image: ImageLease; capturedAt: string; source: 'pc_game' | 'emulator' | null };

const previewStates: Record<string, ScreenshotState | undefined> = {
  media_waiting_run: 'waiting_run',
  media_waiting_for_game: 'waiting_for_game',
  media_window_not_ready: 'window_not_ready',
  media_emulator_not_ready: 'emulator_not_ready',
  media_preview_unavailable: 'unavailable'
};
const previews = '/control/v1/media/previews';

export function readLiveScreenshot(client: ControlClient, media: MediaPool, key: LiveScreenshotKey,
  signal: AbortSignal): Promise<LiveScreenshot> {
  const authority = client.authoritySignal;
  const active = AbortSignal.any([authority, signal]);
  active.throwIfAborted();
  return client.trackExternalWrite(async () => {
    let grant: Record<string, unknown>;
    try {
      grant = await client.write(previews, {
        format: 'nexus.control.media-grant', version: 1, runId: key.runId, attemptId: key.attemptId
      }, objectValue, undefined, authority);
    } catch (error) {
      active.throwIfAborted();
      if (error instanceof ControlFailure && error.status === 409) {
        const state = previewStates[error.code];
        if (state) return { state };
      }
      throw error;
    }
    const previewId = stringValue(grant.previewId);
    if (!/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(previewId)) throw new Error('media_preview_identity_invalid');
    const path = previews + '/' + previewId;
    let image: ImageLease | undefined;
    try {
      active.throwIfAborted();
      if (grant.runId !== key.runId || grant.attemptId !== key.attemptId) throw new Error('media_preview_identity_invalid');
      image = await media.acquire(path + '/frame', active);
      active.throwIfAborted();
      if (image.blob.type !== 'image/png' || image.blob.size < 33 || image.blob.size > 8 * 1024 * 1024 ||
          image.height > 360 || !image.capturedAt || !Number.isFinite(Date.parse(image.capturedAt)))
        throw new Error('media_preview_response_invalid');
      const source = grant.source === 'pc_game' || grant.source === 'emulator' ? grant.source : null;
      return { state: 'ready', image, capturedAt: image.capturedAt, source };
    } catch (error) {
      image?.release();
      active.throwIfAborted();
      if (error instanceof ControlFailure && error.status === 409) {
        const state = previewStates[error.code];
        if (state) return { state };
      }
      throw error;
    } finally {
      try { if (!authority.aborted) await client.write(path + '/close', null, objectValue, undefined, authority); }
      catch (error) { image?.release(); throw error; }
    }
  });
}
