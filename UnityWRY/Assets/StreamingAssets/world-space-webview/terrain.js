const form = document.getElementById('builder');
const map = document.getElementById('map');
const ctx = map.getContext('2d');
const settings = document.getElementById('settings');
const build = document.getElementById('build');
const message = document.getElementById('status');
const mib = 1024 * 1024;
let centerX = 0.48, centerZ = 0.54;

function elevation(x, z, crater) {
  const dx = x - centerX, dz = z - centerZ;
  const detail = Math.sin(23 * x + 6 * z) * Math.cos(21 * z - 5 * x);
  const r = Math.sqrt(dx * dx + dz * dz) * (1 + detail * 0.09);
  const ridge = crater ? Math.exp(-160 * (r - 0.23) ** 2) : Math.exp(-12 * r * r) * Math.max(0, 1 - r);
  const edge = Math.min(1, 9 * Math.min(x, z, 1 - x, 1 - z));
  return edge * (0.025 + ridge * (0.80 + 0.1 * detail + 0.025 * Math.sin(90 * x) * Math.cos(87 * z)));
}

function preview() {
  const n = map.width, image = ctx.createImageData(n, n);
  const crater = form.elements.shape.value === 'crater';
  for (let y = 0; y < n; y++) {
    for (let x = 0; x < n; x++) {
      const h = elevation(x / (n - 1), 1 - y / (n - 1), crater);
      const contour = (h * 12) % 1 > 0.88 ? 30 : 0;
      const i = 4 * (y * n + x);
      image.data[i] = 48 + 184 * h - contour;
      image.data[i + 1] = 93 + 136 * h - contour;
      image.data[i + 2] = 83 + 77 * h - contour;
      image.data[i + 3] = 255;
    }
  }
  ctx.putImageData(image, 0, 0);
  const nSamples = Number(form.elements.size.value);
  message.textContent = nSamples.toLocaleString() + ' × ' + nSamples.toLocaleString() + ' elevations ready to send.';
}
map.addEventListener('click', event => {
  if (build.disabled) return;
  const r = map.getBoundingClientRect();
  centerX = Math.max(.25, Math.min(.75, (event.clientX - r.left) / r.width));
  centerZ = Math.max(.25, Math.min(.75, 1 - (event.clientY - r.top) / r.height));
  preview();
});
form.addEventListener('change', preview);
form.addEventListener('submit', async event => {
  event.preventDefault();
  if (build.disabled) return;
  settings.disabled = build.disabled = true;
  const size = Number(form.elements.size.value);
  const crater = form.elements.shape.value === 'crater';
  const rowsPerRequest = Math.floor(mib / (2 * size));
  try {
    for (let row = 0; row < size; row += rowsPerRequest) {
      const rows = Math.min(rowsPerRequest, size - row);
      const samples = new Uint16Array(rows * size);
      for (let z = 0; z < rows; z++)
        for (let x = 0; x < size; x++)
          samples[z * size + x] = Math.round(65535 * elevation(x / (size - 1), (row + z) / (size - 1), crater));
      const response = await fetch(window.terrainUrl + size + '?' + row, { method: 'POST', body: samples });
      if (!response.ok) throw new Error('Unity returned ' + response.status);
      const received = (row + rows) * size * 2 / mib;
      message.textContent = 'Unity received ' + received.toFixed(1) + ' of ' + (size * size * 2 / mib).toFixed(1) + ' MiB.';
    }
    message.textContent = 'Terrain built. Click a slope on the Unity table to drop a ball.';
  } catch (error) {
    console.error(error);
    message.textContent = 'Transfer interrupted. Click Build in Unity to start again.';
  } finally {
    settings.disabled = build.disabled = false;
  }
});
preview();
