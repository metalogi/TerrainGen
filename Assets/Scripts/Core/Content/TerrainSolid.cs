using UnityEngine;

namespace Sonoma.Core.Content
{
    // On the collider of a chunk's trunks and rocks (TerrainSolids): says which of them a ray hit.
    public sealed class TerrainSolid : MonoBehaviour
    {
        internal TerrainSolids Owner;
        internal int           Body;

        // What a ray or a cast of a shape hit, if it was a tree or a rock. A cast of a shape gives no triangle where it
        // starts out touching, and then the answer is no.
        public static bool Of(in RaycastHit hit, out SolidHit thing)
        {
            thing = default;
            return hit.triangleIndex >= 0 && hit.collider != null && hit.collider.TryGetComponent(out TerrainSolid s) &&
                   s.Owner != null && s.Owner.TryGet(s.Body, hit.triangleIndex, out thing);
        }
    }
}
