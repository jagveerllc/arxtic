// @ts-check
// Each provider's state (repositories, files, pages, channels, issues), replaced and read through `/_state`, and
// reset to the provider's `initialState()` (usually its fixtures).

/** @param {Map<string, import('../server.mjs').Provider>} providers */
export function createStateStore(providers) {
  /** @type {Map<string, any>} */
  const states = new Map();
  /** @param {string} name */
  const initial = (name) => structuredClone(providers.get(name)?.initialState?.() ?? {});
  return {
    /** @param {string} name */
    get(name) {
      if (!states.has(name)) states.set(name, initial(name));
      return states.get(name);
    },
    /** @param {string} name @param {unknown} value */
    set(name, value) {
      states.set(name, structuredClone(value));
    },
    /** @param {string} [name] */
    reset(name) {
      if (name) states.delete(name);
      else states.clear();
    },
  };
}
