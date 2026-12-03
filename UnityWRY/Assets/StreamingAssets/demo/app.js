"use strict";

const $ = (id) => document.getElementById(id);
const form = $("batch");

function log(message) {
  const item = document.createElement("li");
  item.textContent = message;
  $("log").prepend(item);
  if ($("log").children.length > 40) $("log").lastChild.remove();
}

function recipe() {
  return { label: $("label").value.trim(), shape: $("shape").value, count: $("count").valueAsNumber };
}

form.addEventListener("input", () => {
  if (form.matches(":valid")) unity.send("configure", recipe());
});
form.addEventListener("submit", (event) => {
  event.preventDefault();
  unity.send("spawn", recipe());
});
$("clear").addEventListener("click", () => unity.send("clear"));
$("spin").addEventListener("change", () => unity.send("spin", $("spin").checked));
$("speed").addEventListener("input", () => {
  $("speed-value").textContent = $("speed").value + "°/s";
  unity.send("speed", Number($("speed").value));
});
$("custom-color").addEventListener("input", () => unity.send("color", $("custom-color").value));

unity.on("hello", (state) => {
  $("runtime").textContent = state.platform + " · Unity " + state.unityVersion;
  $("label").value = state.batch.label;
  $("shape").value = state.batch.shape;
  $("count").value = state.batch.count;
  $("spin").checked = state.spin;
  $("speed").value = state.speed;
  $("speed-value").textContent = state.speed + "°/s";
  $("custom-color").value = state.color;
});
unity.on("stats", (stats) => {
  $("fps").textContent = Math.round(stats.fps);
  $("bodies").textContent = stats.bodies;
  $("angle").textContent = Math.round(stats.angle) + "°";
});
unity.on("log", log);
unity.send("ready");
