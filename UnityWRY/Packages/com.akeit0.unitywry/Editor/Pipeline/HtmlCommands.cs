#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Unity.Pipeline.Commands;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityWry.Editor.Pipeline
{
    internal static class HtmlCommands
    {
        private const string Group = "unitywry";
        private const string DefaultSelector =
            "button, input:not([type=hidden]), select, textarea, a[href], [role=button]";
        private static readonly ConditionalWeakTable<IWebView, string> ViewIds = new();

        internal enum HtmlAction { Inspect, Click, SetValue, Wait }

        [CliGroupCommand(Group, "List the open UnityWRY Play Mode and UI Toolkit preview browsers.",
            Effect = CommandEffect.ReadOnly)]
        internal static ExitCode Views(CommandContext cmd)
        {
            foreach (var target in OpenViews())
            {
                var browser = target.browser;
                cmd.Result.WriteRecord(new
                {
                    view = target.id,
                    target.kind,
                    target.name,
                    url = browser.Url,
                    title = browser.Title,
                    isLoading = browser.IsLoading
                });
            }
            return ExitCode.Success;
        }

        [CliGroupCommand(Group, "Inspect or exercise HTML controls with a CSS selector. Actions use DOM events.")]
        internal static async Task<ExitCode> Html(
            CommandContext cmd,
            [CliArg("action", "Inspect, Click, SetValue, or Wait.")] HtmlAction action = HtmlAction.Inspect,
            [CliArg("selector", "CSS selector in the top-level document. Inspect defaults to common controls.")] string selector = "",
            [CliArg("view", "View ID from 'unitywry views'. Optional when exactly one view is open.")] string view = "",
            [CliArg("value", "Value to set, or the exact value or trimmed text to wait for.")] string? value = null)
        {
            if (!Enum.IsDefined(typeof(HtmlAction), action))
                return Fail(cmd, ExitCode.InvalidUsage, "Unknown HTML action.");
            if (string.IsNullOrWhiteSpace(selector) && action != HtmlAction.Inspect)
                return Fail(cmd, ExitCode.InvalidUsage, "Supply --selector for this action.");
            if (action == HtmlAction.SetValue && value == null)
                return Fail(cmd, ExitCode.InvalidUsage, "SetValue requires --value.");
            if ((action == HtmlAction.Click || action == HtmlAction.Inspect) && value != null)
                return Fail(cmd, ExitCode.InvalidUsage, "--value applies to SetValue and Wait.");

            var targets = OpenViews().Where(target => string.IsNullOrEmpty(view) || target.id == view).ToArray();
            if (targets.Length == 0)
                return Fail(cmd, ExitCode.NotFound, "No matching open WebView. Use 'unitywry views' to find available views.");
            if (targets.Length != 1)
                return Fail(cmd, ExitCode.InvalidUsage, "Multiple WebViews are open. Pass --view with an ID from 'unitywry views'.");

            var target = targets[0];
            string expression = DomAction + "(" + Json.String(action.ToString()) + ","
                + Json.String(string.IsNullOrWhiteSpace(selector) ? DefaultSelector : selector) + ","
                + Json.String(value) + ")";

            PageResult page;
            try
            {
                page = await target.browser.EvalAsync<PageResult>(expression, cmd.CancellationToken);
                while (action == HtmlAction.Wait && page.error == null && !page.satisfied && page.matched < 2)
                {
                    await Task.Delay(100, cmd.CancellationToken);
                    page = await target.browser.EvalAsync<PageResult>(expression, cmd.CancellationToken);
                }
            }
            catch (OperationCanceledException) when (!cmd.CancellationToken.IsCancellationRequested)
            {
                return Fail(cmd, ExitCode.Failed, "The document changed or the WebView closed during the action.");
            }
            catch (InvalidOperationException error)
            {
                // A page exception, such as an invalid CSS selector.
                return Fail(cmd, ExitCode.InvalidUsage, error.Message);
            }

            if (page.error != null)
                return Fail(cmd, ExitCode.Failed, page.error);
            if (action != HtmlAction.Inspect && page.matched == 0)
                return Fail(cmd, ExitCode.NotFound, $"No element matches '{selector}'.");
            if (action != HtmlAction.Inspect && page.matched > 1)
                return Fail(cmd, ExitCode.InvalidUsage, $"'{selector}' matches {page.matched} elements. Use a unique selector.");

            cmd.Result.Write(new
            {
                view = target.id,
                url = target.browser.Url,
                action = action.ToString(),
                page.matched,
                page.elements
            });
            return ExitCode.Success;
        }

        private static IEnumerable<(string id, string kind, string name, IWebView browser)> OpenViews()
        {
#if UNITY_6000_4_OR_NEWER
            var components = UnityEngine.Object.FindObjectsByType<WebView>();
#else
            var components = UnityEngine.Object.FindObjectsByType<WebView>(FindObjectsSortMode.None);
#endif
            foreach (var component in components)
            {
                if (component.IsOpen)
                    yield return (ViewId(component), "gameView", component.gameObject.name, component);
            }

            foreach (var window in Resources.FindObjectsOfTypeAll<EditorWindow>())
            {
                foreach (var preview in window.rootVisualElement.Query<WryPreviewElement>().ToList())
                {
                    if (preview.IsOpen)
                        yield return (ViewId(preview), "editorPreview", preview.Source, preview);
                }
            }
        }

        private static string ViewId(IWebView browser) =>
            ViewIds.GetValue(browser, _ => Guid.NewGuid().ToString("N"));

        private static ExitCode Fail(CommandContext cmd, ExitCode code, string message)
        {
            cmd.Log.Error(message);
            return code;
        }

        [Serializable]
        private sealed class PageResult
        {
            public int matched = 0;
            public bool satisfied = false;
            public string? error = null;
            public Element[] elements = Array.Empty<Element>();
        }

        [Serializable]
        private sealed class Element
        {
            public string tag = "";
            public string id = "";
            public string name = "";
            public string type = "";
            public string label = "";
            public string text = "";
            public string? value = null;
            public bool isChecked = false;
            public bool disabled = false;
            public bool readOnly = false;
            public bool visible = false;
            public Option[] options = Array.Empty<Option>();
        }

        [Serializable]
        private sealed class Option
        {
            public string label = "";
            public string value = "";
            public bool disabled = false;
            public bool selected = false;
        }

        private const string DomAction = @"((action, selector, value) => {
  const text = element => (element.innerText ?? element.textContent ?? '').trim();
  const toggle = element => element.matches('input[type=checkbox], input[type=radio]');
  const readValue = element => {
    if (element.matches('input[type=password], input[type=file]')) return null;
    if (toggle(element)) return String(element.checked);
    return typeof element.value === 'string' ? element.value : null;
  };
  const disabled = element => element.matches(':disabled') || !!element.closest('[aria-disabled=true], [inert]');
  const optionDisabled = option => option.disabled || !!option.closest('optgroup:disabled');
  const visible = element => element.getClientRects().length > 0 &&
    getComputedStyle(element).visibility === 'visible';
  const describe = element => ({
    tag: element.localName,
    id: element.id,
    name: element.getAttribute('name') ?? '',
    type: element.type ?? '',
    label: (element.getAttribute('aria-label') ??
      Array.from(element.labels ?? [], text).join(' ')).slice(0, 256),
    text: text(element).slice(0, 256),
    value: readValue(element)?.slice(0, 256) ?? null,
    isChecked: toggle(element) && element.checked,
    disabled: disabled(element),
    readOnly: element.readOnly === true,
    visible: visible(element),
    options: element.matches('select') ? Array.from(element.options).slice(0, 50).map(option => ({
      label: option.label,
      value: option.value,
      disabled: optionDisabled(option),
      selected: option.selected
    })) : []
  });

  const matches = document.querySelectorAll(selector);
  const matched = matches.length;
  if (action === 'Inspect') {
    const elements = Array.from({ length: Math.min(matched, 50) }, (_, index) => describe(matches[index]));
    return { matched, elements };
  }
  if (matched !== 1) return { matched };
  const element = matches[0];
  if (action === 'Wait') {
    const actual = readValue(element) ?? text(element);
    const satisfied = value === null || actual === value;
    return satisfied ? { matched, satisfied, elements: [describe(element)] } : { matched, satisfied };
  }
  if (!visible(element) || disabled(element)) return { error: 'The element is hidden or disabled.' };
  if (action === 'Click') {
    if (typeof element.click !== 'function') return { error: 'The element does not support click().' };
    element.click();
  } else {
    const editableInput = element.matches('input') &&
      !['button', 'checkbox', 'file', 'hidden', 'image', 'radio', 'reset', 'submit'].includes(element.type);
    if (!editableInput && !element.matches('select, textarea'))
      return { error: 'SetValue requires an editable input, select, or textarea. Use Click for checkboxes and radios.' };
    if (element.readOnly) return { error: 'The element is read-only.' };
    if (element.matches('select')) {
      const option = Array.from(element.options).find(option =>
        option.value === value && !optionDisabled(option));
      if (!option) return { error: 'No enabled option has the requested value.' };
      element.selectedIndex = option.index;
    } else {
      // Use the browser setter so frameworks can observe the change in their input handlers.
      const control = editableInput ? HTMLInputElement : HTMLTextAreaElement;
      Object.getOwnPropertyDescriptor(control.prototype, 'value').set.call(element, value);
    }
    element.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
    element.dispatchEvent(new Event('change', { bubbles: true }));
  }
  return { matched, elements: [describe(element)] };
})";
    }
}
