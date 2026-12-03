using UnityEngine;

namespace UnityWryDemo
{
    [AddComponentMenu("UnityWRY/Samples/Range Marker")]
    public sealed class RangeMarker : MonoBehaviour
    {
        public const float MinRadius = 0.1f;
        public const float MaxRadius = 10f;

        [SerializeField, Range(MinRadius, MaxRadius)] private float radius = 3f;
        [SerializeField, ColorUsage(false)] private Color tint = new Color32(87, 215, 173, 255);

        private void OnDrawGizmosSelected()
        {
            Gizmos.color = tint;
            Gizmos.DrawWireSphere(transform.position, radius);
        }
    }
}
