// Installed in an isolated WebKit world in every frame. Only a user interacting
// with an editable control should transfer the keyboard from Unity to AppKit.
(() => {
  const handler = window.webkit.messageHandlers.unityWryTextInput;
  let ownsKeyboard = false;

  function editing(node) {
    if (!(node instanceof HTMLElement) || node.getRootNode().activeElement !== node) return false;
    if (node.isContentEditable) return true;
    if (!node.matches(":read-write")) return false;
    return node instanceof HTMLTextAreaElement || (node instanceof HTMLInputElement &&
      ["text", "search", "email", "url", "tel", "password", "number"].includes(node.type));
  }
  function update(event) {
    if (!event.isTrusted || (event.type === "keyup" && event.key !== "Tab")) return;
    ownsKeyboard = event.composedPath().some(editing);
    handler.postMessage(ownsKeyboard);
  }
  function release() {
    if (ownsKeyboard) handler.postMessage(false);
    ownsKeyboard = false;
  }
  window.addEventListener("focusout", event => {
    if (!event.isTrusted || !ownsKeyboard) return;
    // WebKit finishes changing activeElement after focusout. A form can move
    // focus or blur itself without a click or Tab.
    setTimeout(() => {
      let node = document.activeElement;
      while (node?.shadowRoot?.activeElement) node = node.shadowRoot.activeElement;
      if (!(node instanceof HTMLIFrameElement) && !editing(node)) release();
    }, 0);
  }, true);
  window.addEventListener("pagehide", release);
  window.addEventListener("click", update, true);
  window.addEventListener("keyup", update, true);
})();
