//! Host-initiated evaluation that awaits a returned Promise. Each engine awaits it
//! natively, so results never pass through page-visible channels and evaluation works
//! with the Unity bridge disabled.

/// An async function body that evaluates `expression`, awaits its value, and returns a
/// JSON envelope: `{"value": "<JSON text>"}` or `{"error": "<message>"}`. Encoding in
/// JS keeps `JSON.stringify` rules identical across engines. `await` is valid inside
/// the expression. The newlines let the expression end with a line comment.
///
/// The expression runs before the body declares anything, so the body's own names
/// cannot shadow page globals such as `value` or `json`.
fn function_body(expression: &str) -> String {
    format!(
        r#"return (async () => (
{expression}
  ))().then(result => {{
  const encoded = JSON.stringify(result);
  if (encoded === undefined) throw new TypeError("Expected a JSON value");
  return JSON.stringify({{value: encoded}});
}}).catch(error => JSON.stringify({{error: String(error)}}));"#
    )
}

/// Reads the envelope produced by `function_body`.
fn decode(envelope: &str) -> Result<String, String> {
    #[derive(serde::Deserialize)]
    struct Envelope {
        value: Option<String>,
        error: Option<String>,
    }
    match serde_json::from_str::<Envelope>(envelope) {
        Ok(Envelope {
            value: Some(value), ..
        }) => Ok(value),
        Ok(Envelope {
            error: Some(error), ..
        }) => Err(error),
        _ => Err("The page returned an invalid evaluation result".into()),
    }
}

#[cfg(target_os = "macos")]
pub(super) fn submit(
    view: &wry::WebView,
    expression: &str,
    receive: impl Fn(Result<String, String>) + 'static,
) -> Result<(), String> {
    use block2::RcBlock;
    use objc2::MainThreadMarker;
    use objc2::rc::Retained;
    use objc2::runtime::AnyObject;
    use objc2_foundation::{NSError, NSString, ns_string};
    use objc2_web_kit::WKContentWorld;
    use wry::WebViewExtMacOS;

    let mtm = MainThreadMarker::new().ok_or("Evaluate on the main thread")?;
    let body = NSString::from_str(&function_body(expression));
    let callback = RcBlock::new(move |value: *mut AnyObject, error: *mut NSError| {
        // WebKit owns both callback arguments for the duration of this call.
        let result = unsafe {
            if let Some(error) = error.as_ref() {
                // A syntax error reaches here; exceptions inside the body are caught in JS.
                let message = error
                    .userInfo()
                    .objectForKey(ns_string!("WKJavaScriptExceptionMessage"))
                    .and_then(|message| message.downcast::<NSString>().ok())
                    .map(|message: Retained<NSString>| message.to_string());
                Err(message.unwrap_or_else(|| error.localizedDescription().to_string()))
            } else {
                value
                    .as_ref()
                    .and_then(|value| value.downcast_ref::<NSString>())
                    .map(NSString::to_string)
                    .ok_or_else(|| "The page returned an invalid evaluation result".to_owned())
            }
        };
        receive(result.and_then(|envelope| decode(&envelope)));
    });
    unsafe {
        view.webview()
            .callAsyncJavaScript_arguments_inFrame_inContentWorld_completionHandler(
                &body,
                None,
                None,
                &WKContentWorld::pageWorld(mtm),
                Some(&callback),
            );
    }
    Ok(())
}

/// Reads a DevTools protocol `Runtime.evaluate` reply. Returns the envelope string.
#[cfg(any(target_os = "windows", test))]
fn devtools_result(reply: &str) -> Result<String, String> {
    let mut reply: serde_json::Value = serde_json::from_str(reply).map_err(|e| e.to_string())?;
    if let Some(details) = reply.get("exceptionDetails") {
        // A syntax error reaches here; exceptions inside the body are caught in JS.
        let message = details["exception"]["description"]
            .as_str()
            .or_else(|| details["text"].as_str())
            .unwrap_or("JavaScript evaluation failed");
        return Err(message.to_owned());
    }
    match reply["result"]["value"].take() {
        serde_json::Value::String(envelope) => Ok(envelope),
        _ => Err("The page returned an invalid evaluation result".into()),
    }
}

/// Reads the message of a failed DevTools protocol call, such as a destroyed context.
#[cfg(any(target_os = "windows", test))]
fn devtools_error(reply: &str) -> Option<String> {
    let reply: serde_json::Value = serde_json::from_str(reply).ok()?;
    reply["message"].as_str().map(str::to_owned)
}

#[cfg(target_os = "windows")]
pub(super) fn submit(
    view: &wry::WebView,
    expression: &str,
    receive: impl Fn(Result<String, String>) + 'static,
) -> Result<(), String> {
    use webview2_com::CallDevToolsProtocolMethodCompletedHandler;
    use windows_core::{HSTRING, w};
    use wry::WebViewExtWindows;

    // ExecuteScript reports a Promise as `{}`. The protocol method awaits it in the
    // page's main world, like WebKit's callAsyncJavaScript.
    let parameters = serde_json::json!({
        "expression": format!("(async () => {{\n{}\n}})()", function_body(expression)),
        "awaitPromise": true,
        "returnByValue": true,
    })
    .to_string();
    let callback =
        CallDevToolsProtocolMethodCompletedHandler::create(Box::new(move |status, reply| {
            let result = match status {
                Ok(()) => devtools_result(&reply),
                Err(error) => Err(devtools_error(&reply).unwrap_or_else(|| error.to_string())),
            };
            receive(result.and_then(|envelope| decode(&envelope)));
            Ok(())
        }));
    unsafe {
        view.webview().CallDevToolsProtocolMethod(
            w!("Runtime.evaluate"),
            &HSTRING::from(parameters),
            &callback,
        )
    }
    .map_err(|error| error.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_body_awaits_the_expression_and_reports_an_envelope() {
        let body = function_body("fetch('/a') // trailing comment");
        assert!(body.starts_with("return (async () => (\nfetch('/a') // trailing comment\n  ))()"));
        assert!(body.contains("return JSON.stringify({value: encoded});"));
        assert!(body.contains(".catch(error => JSON.stringify({error: String(error)}));"));
    }

    #[test]
    fn the_expression_sees_no_names_declared_by_the_body() {
        // Every declaration follows the expression and lives inside a callback, so a page
        // global such as `value` resolves to the page's binding.
        let body = function_body("value");
        let expression = body.find("\nvalue\n").unwrap();
        for declaration in ["const ", "let ", "var ", "function "] {
            assert!(
                body.find(declaration).is_none_or(|at| at > expression),
                "{declaration}"
            );
        }
    }

    #[test]
    fn envelopes_decode_to_json_text_or_an_error() {
        assert_eq!(decode(r#"{"value":"[1,\"a\"]"}"#), Ok(r#"[1,"a"]"#.into()));
        assert_eq!(decode(r#"{"value":"null"}"#), Ok("null".into()));
        assert_eq!(
            decode(r#"{"error":"TypeError: boom"}"#),
            Err("TypeError: boom".into())
        );
        for invalid in ["", "{}", r#"{"value":1}"#, "[]", "\"text\""] {
            assert!(decode(invalid).is_err(), "{invalid}");
        }
    }

    #[test]
    fn devtools_replies_yield_the_envelope_or_the_exception() {
        assert_eq!(
            devtools_result(r#"{"result":{"type":"string","value":"{\"value\":\"2\"}"}}"#),
            Ok(r#"{"value":"2"}"#.into())
        );
        let syntax = r#"{"result":{"type":"object","subtype":"error"},
            "exceptionDetails":{"text":"Uncaught","exception":{"description":"SyntaxError: Unexpected token ')'"}}}"#;
        assert_eq!(
            devtools_result(syntax),
            Err("SyntaxError: Unexpected token ')'".into())
        );
        assert!(devtools_result(r#"{"result":{"type":"undefined"}}"#).is_err());
        assert_eq!(
            devtools_error(r#"{"code":-32000,"message":"Execution context was destroyed."}"#),
            Some("Execution context was destroyed.".into())
        );
        assert_eq!(devtools_error("not json"), None);
    }
}
