"""Click a swatch to exercise the optional macOS texture host and its native WebKit events."""

import json
from pathlib import Path
import subprocess
import sys


HOST = (Path(__file__).resolve().parents[2] / "UnityWRY/Packages"
        / "com.akeit0.unitywry/Tools~/macOS/wry_preview")
PAGE = """
<input id="swatch" type="color" value="#112233"
       style="position:absolute;left:0;top:0;width:60px;height:36px">
<script>
const events = [];
for (const name of ["input", "change"]) {
    swatch.addEventListener(name, event => {
        events.push([name, event.isTrusted, swatch.value]);
        if (name === "change") unity.postMessage(JSON.stringify(events));
    });
}
</script>
"""


def main():
    if sys.platform != "darwin":
        sys.exit("This diagnostic requires macOS.")
    with subprocess.Popen([HOST], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8") as host:
        def send(message):
            host.stdin.write(json.dumps(message) + "\n")
            host.stdin.flush()

        try:
            send({"open": {"html": PAGE, "width": 320, "height": 160, "incognito": True}})
            for line in host.stdout:
                event = json.loads(line)
                if event["event"] == "page" and event["kind"] == 3:  # LoadFinished
                    send({"command": "popupAnchor",
                          "value": {"x": 250, "y": 200, "width": 320, "height": 160}})
                    for kind in ("mousePressed", "mouseReleased"):
                        send({"command": "input", "value": {
                            "method": "Input.dispatchMouseEvent",
                            "params": {"type": kind, "x": 30, "y": 18, "button": "left",
                                       "buttons": int(kind == "mousePressed"), "clickCount": 1},
                        }})
                    print("Select a different swatch in the WebKit popover. Ctrl-C exits.", flush=True)
                elif event["event"] == "page" and event["kind"] == 1:  # Message
                    events = json.loads(event["value"])
                    print(events)
                    if ([item[0] for item in events][-2:] != ["input", "change"]
                            or not all(item[1] for item in events)
                            or events[-1][2] == "#112233"):
                        sys.exit("Unexpected WebKit events.")
                    return
            sys.exit("The preview host exited before a color was selected.")
        finally:
            host.stdin.close()


if __name__ == "__main__":
    main()
