function(post, receiveToken) {
  if (window.unity && window.unity.__wry) return;
  const listeners = new Map();
  const prefix = "\x1euw:";
  const notify = (key, type, data) => {
    const handlers = listeners.get(key);
    if (handlers) for (const fn of [...handlers]) {
      try { fn(data, type); } catch (error) { console.error(error); }
    }
  };
  const emit = (type, data) => {
    notify(type, type, data);
    if (type !== "*") notify("*", type, data);
    document.dispatchEvent(new CustomEvent("unitymessage", { detail: { type, data } }));
  };
  // Page code cannot replace the bridge that Unity delivers messages through.
  Object.defineProperty(window, "unity", { enumerable: true, value: Object.freeze({
    __wry: true,
    postMessage(text) {
      text = String(text);
      post(text.startsWith(prefix) || text.includes("\0") ? prefix + "\n" + JSON.stringify(text) : text);
    },
    send(type, data) {
      if (typeof type !== "string" || !type.length) throw new TypeError("Expected a nonempty message type");
      const json = JSON.stringify(data === undefined ? null : data);
      if (json === undefined) throw new TypeError("Expected a JSON payload");
      // A JSON string never contains a literal newline. Leave the payload as plain JSON.
      post(prefix + JSON.stringify(type) + "\n" + json);
    },
    on(type, fn) {
      let set = listeners.get(type);
      if (!set) listeners.set(type, (set = new Set()));
      set.add(fn);
      return () => set.delete(fn);
    },
    off(type, fn) { listeners.get(type)?.delete(fn); },
    // Unity delivers [type, json] entries with this view's token, which page code never sees.
    __receive(token, entries) {
      if (token !== receiveToken) return;
      for (let i = 0; i < entries.length; i++) {
        const entry = entries[i];
        try { emit(entry[0], JSON.parse(entry[1])); } catch (error) { console.error(error); }
      }
    },
  }) });
}
