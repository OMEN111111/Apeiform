export function createManifestPane({ call, getProject, onManifestChanged }) {
  const cache = new Map();

  function cacheDoc(doc) {
    if (!doc?.manifestId) return;
    cache.set(doc.manifestId, doc);
  }

  async function refreshAll() {
    const manifestPath = getProject()?.manifestPath;
    if (!manifestPath) {
      cache.clear();
      return [];
    }
    try {
      const list = await call('manifest.list', { manifestPath });
      cache.clear();
      for (const item of list ?? []) cache.set(item.manifestId, item);
      onManifestChanged?.();
      return list ?? [];
    } catch {
      return [];
    }
  }

  async function createManifest(name, canvasId) {
    const manifestPath = getProject()?.manifestPath;
    if (!manifestPath) throw new Error('No active project.');
    const doc = await call('manifest.create', {
      manifestPath,
      name,
      canvasId,
      gridUnitMeters: 0.25,
      coordinatePreset: 'blender',
      source: 'ui',
    });
    cacheDoc(doc);
    onManifestChanged?.();
    return doc;
  }

  return {
    refreshAll,
    createManifest,
    openForManifest: async () => false,
    openGateHistory: async () => false,
    getOverview: (manifestId) => cache.get(manifestId) ?? null,
    cacheDoc,
    listCached: () => [...cache.values()],
  };
}
