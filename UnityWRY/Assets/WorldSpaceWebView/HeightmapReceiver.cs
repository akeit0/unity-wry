using System;
using System.Globalization;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityWry;

namespace UnityWryDemo
{
    [RequireComponent(typeof(MeshFilter), typeof(MeshCollider), typeof(MeshRenderer))]
    public sealed class HeightmapReceiver : MonoBehaviour
    {
        [SerializeField] private TextMesh readout;
        [SerializeField] private Transform progressBar;
        [SerializeField] private Rigidbody ball;
        private const int Cells = 64, Side = Cells + 1;
        private readonly Vector3[] _vertices = new Vector3[Side * Side];
        private Mesh _mesh;
        private MeshCollider _collider;
        private int _nextRow, _inputSize;

        private void Awake()
        {
            _collider = GetComponent<MeshCollider>();
            _mesh = new Mesh { name = "Elevation grid" };
            _mesh.MarkDynamic();
            var triangles = new int[Cells * Cells * 6];
            int t = 0;
            for (int z = 0; z < Side; z++)
            {
                for (int x = 0; x < Side; x++)
                {
                    int i = z * Side + x;
                    _vertices[i] = new Vector3(3.94f * x / Cells, 0, 3.72f * z / Cells);
                    if (x == Cells || z == Cells) continue;
                    triangles[t++] = i;
                    triangles[t++] = i + Side;
                    triangles[t++] = i + 1;
                    triangles[t++] = i + 1;
                    triangles[t++] = i + Side;
                    triangles[t++] = i + Side + 1;
                }
            }
            _mesh.vertices = _vertices;
            _mesh.triangles = triangles;
            _mesh.RecalculateNormals();
            GetComponent<MeshFilter>().sharedMesh = _mesh;
        }

        public void Receive(WebResourceRequest request, WebResourceResponder reply)
        {
            int size = request.Path switch { "/heights/4097" => 4097, "/heights/513" => 513, _ => 0 };
            if (size == 0 || request.Method != "POST" ||
                !int.TryParse(request.Query, NumberStyles.None, CultureInfo.InvariantCulture, out int row) || row >= size)
            {
                reply.RespondText("Expected a terrain strip", statusCode: 400);
                return;
            }
            int stride = size * sizeof(ushort);
            int rows = Math.Min(1024 * 1024 / stride, size - row);
            if (request.Body.Length != rows * stride ||
                (row != 0 && (size != _inputSize || row != _nextRow)))
            {
                reply.RespondText("Incomplete or out-of-order terrain strip", statusCode: 409);
                return;
            }
            if (row == 0)
            {
                ball.gameObject.SetActive(false);
                _inputSize = size;
                _collider.sharedMesh = null;
                for (int i = 0; i < _vertices.Length; i++) _vertices[i].y = 0;
            }

            // Keep the highest sample in each display cell so small peaks survive downsampling.
            var samples = MemoryMarshal.Cast<byte, ushort>(request.Body.Span);
            int step = (size - 1) / Cells;
            for (int z = 0; z < rows; z++)
            {
                int destRow = (row + z) / step * Side;
                for (int x = 0; x < size; x++)
                {
                    ref Vector3 vertex = ref _vertices[destRow + x / step];
                    vertex.y = Mathf.Max(vertex.y, samples[z * size + x] * (1.75f / 65535));
                }
            }
            _mesh.vertices = _vertices;
            _mesh.RecalculateNormals();
            _mesh.RecalculateBounds();
            _nextRow = row + rows;
            if (_nextRow == size) _collider.sharedMesh = _mesh;
            progressBar.localScale = new Vector3((float)_nextRow / size, 1, 1);
            double mib = (double)_nextRow * stride / (1024 * 1024);
            readout.text = mib.ToString("0.0", CultureInfo.InvariantCulture) + " MiB received";
            reply.Respond(204, "text/plain", ReadOnlySpan<byte>.Empty);
        }

        public void DropBall(Ray ray)
        {
            if (!_collider.Raycast(ray, out var hit, 100)) return;
            ball.gameObject.SetActive(true);
            ball.position = hit.point + Vector3.up * 0.45f;
            ball.linearVelocity = ball.angularVelocity = Vector3.zero;
            ball.WakeUp();
        }

        private void OnDestroy() => Destroy(_mesh);
    }
}
