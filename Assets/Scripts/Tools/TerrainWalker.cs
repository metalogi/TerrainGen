using UnityEngine;

// Someone on foot on any topology (Docs/M7_Content_Plan.md, M7g, H8): a capsule moved by casts against what collides, its
// gravity along the surface's own up. Not a CharacterController, which always stands along world Y. It needs no physics
// step, and none runs.
//
// It works in render space, and keeps only a place relative to where it is told it stands, so a rebase between two steps
// does not concern it.
public sealed class TerrainWalker
{
    public float Radius = 0.3f, Height = 1.85f;
    public float StepUp = 0.45f;             // what it climbs without a jump
    public float MaxSlope = 55f;             // degrees: steeper ground is a wall, and it slides down it
    public float Gravity = 9.81f;
    public int   Layers = Physics.DefaultRaycastLayers;

    const float Skin = 0.02f;                // kept between it and everything, so that no cast starts touching

    public bool  Grounded { get; private set; }
    public float Rising   { get; private set; }      // metres a second along up

    readonly RaycastHit[] _hits = new RaycastHit[16];
    readonly Collider[]   _near = new Collider[16];
    readonly CapsuleCollider _body;                  // what Unity measures overlaps with; never in the scene's way

    public TerrainWalker(CapsuleCollider body) => _body = body;

    public void Stop() { Grounded = false; Rising = 0f; }

    // feet, moved by walk (metres, along the ground) over dt seconds. `floor` is how high the ground is known to be above
    // the feet, along up, or -infinity: where no collider has come in yet it holds them, and nothing falls far below it.
    // `sunk` is how far under it they may be, since the ground that collides is not quite that.
    public Vector3 Step(Vector3 feet, Vector3 up, Vector3 walk, float jump, float dt, float floor, float sunk)
    {
        if (dt <= 0f) return feet;
        walk = Vector3.ProjectOnPlane(walk, up);
        feet = Free(feet, up);

        if (Grounded && jump > 0f) { Rising = jump; Grounded = false; }
        bool stood = Grounded;
        if (!stood) Rising = Mathf.Max(Rising - Gravity * dt, -50f);

        // Along the ground: up by a step, across, and down again, so that a root or a small stone is no wall.
        Vector3 at = feet;
        if (walk.sqrMagnitude > 0f)
        {
            float up1 = stood ? Reach(at, up, up, StepUp) : 0f;
            Vector3 over = Slide(at + up * up1, up, walk);
            bool    lands = Cast(over, up, -up, up1 + Skin, out RaycastHit step);
            // A step that ends where no one can stand, as on a trunk's side, is not taken: it goes round on the flat.
            if (up1 > 0f && lands && !Walkable(step, over, up)) at = Slide(at, up, walk);
            else at = over - up * (lands ? Mathf.Clamp(step.distance - Skin, 0f, up1) : up1);
        }

        // Up or down.
        Grounded = false;
        float fall = stood ? StepUp : -Rising * dt;
        if (fall < 0f)
        {
            float risen = Reach(at, up, up, -fall);
            if (risen < -fall) Rising = 0f;
            at += up * risen;
        }
        else if (Cast(at, up, -up, fall + Skin, out RaycastHit hit))
        {
            float gone = Mathf.Max(hit.distance - Skin, 0f);
            at -= up * gone;
            if (Walkable(hit, at, up)) { Grounded = true; Rising = 0f; }
            else
            {
                // Too steep to stand on: down along it, as far as it would have fallen. Whoever stood until now was not
                // falling, only feeling for the ground a step down. The skin was not fallen through: taken off as well, it
                // is the whole of a short frame's fall, and no one slides at 200 frames a second.
                Vector3 down = Vector3.ProjectOnPlane(-up, hit.normal);
                float   left = Mathf.Max(stood ? 0f : fall - gone, Gravity * dt * dt);
                if (down.sqrMagnitude > 1e-6f) at = Slide(at, up, down.normalized * left);
                Rising = Mathf.Max(Rising, -4f);
            }
        }
        else if (!stood) at -= up * fall;
        // Walked off an edge: the next step falls.

        // Where nothing has come in to stand on, the known height is the ground itself.
        float below = floor - Vector3.Dot(at - feet, up);
        if (below > 0f && !Physics.Raycast(at + up * 2f, -up, 2f + sunk, Layers, QueryTriggerInteraction.Ignore)) sunk = 0f;
        if (below > sunk)
        {
            at += up * below;
            Grounded = true;
            Rising = 0f;
        }
        return at;
    }

    // Steep for a capsule is the ground's own steepness, not the edge's its round end happens to touch.
    bool Walkable(in RaycastHit hit, Vector3 at, Vector3 up)
    {
        if (Vector3.Angle(hit.normal, up) <= MaxSlope) return true;
        return Physics.Raycast(hit.point + up * 0.1f, -up, out RaycastHit under, 0.2f, Layers, QueryTriggerInteraction.Ignore) &&
               under.collider != _body && Vector3.Angle(under.normal, up) <= MaxSlope;
    }

    // Along `move`, and along whatever stops it.
    Vector3 Slide(Vector3 at, Vector3 up, Vector3 move)
    {
        Vector3 wanted = move, last = Vector3.zero;
        for (int i = 0; i < 4 && move.sqrMagnitude > 1e-8f; i++)
        {
            float length = move.magnitude;
            Vector3 way = move / length;
            if (!Cast(at, up, way, length + Skin, out RaycastHit hit)) return at + move;
            // The skin is kept square to the surface, not along the way.
            float gone = Mathf.Clamp(hit.distance - Skin / Mathf.Max(-Vector3.Dot(way, hit.normal), 0.1f), 0f, length);
            at += way * gone;
            Vector3 normal = hit.normal;
            // A wall does not lift anyone.
            if (Vector3.Angle(normal, up) > MaxSlope)
            {
                Vector3 flat = Vector3.ProjectOnPlane(normal, up);
                if (flat.sqrMagnitude > 1e-6f) normal = flat.normalized;
            }
            move = Vector3.ProjectOnPlane(way * (length - gone), normal);
            // Between two walls: along the line where they meet.
            if (i > 0 && Vector3.Dot(move, last) < 0f) move = Vector3.Project(move, Vector3.Cross(last, normal).normalized);
            if (Vector3.Dot(move, wanted) < 0f) break;
            last = normal;
        }
        return at;
    }

    // How far it can go a way, up to `most`.
    float Reach(Vector3 at, Vector3 up, Vector3 way, float most) =>
        Cast(at, up, way, most + Skin, out RaycastHit hit) ? Mathf.Clamp(hit.distance - Skin, 0f, most) : most;

    bool Cast(Vector3 at, Vector3 up, Vector3 way, float distance, out RaycastHit nearest)
    {
        nearest = default;
        int   n = Physics.CapsuleCastNonAlloc(at + up * (Radius + Skin), at + up * (Height - Radius), Radius, way, _hits, distance, Layers, QueryTriggerInteraction.Ignore);
        float least = float.PositiveInfinity;
        for (int i = 0; i < n; i++)
        {
            var h = _hits[i];
            // distance 0 is what it was touching already, which says nothing about where: Free's business.
            if (h.collider == _body || h.distance <= 0f || h.distance >= least) continue;
            least = h.distance;
            nearest = h;
        }
        return n > 0 && least < float.PositiveInfinity;
    }

    // Out of anything it is inside: a collider that came in round it.
    Vector3 Free(Vector3 at, Vector3 up)
    {
        if (_body == null) return at;
        for (int turn = 0; turn < 3; turn++)
        {
            int  n = Physics.OverlapCapsuleNonAlloc(at + up * (Radius + Skin), at + up * (Height - Radius), Radius, _near, Layers, QueryTriggerInteraction.Ignore);
            bool moved = false;
            Quaternion stand = Quaternion.FromToRotation(Vector3.up, up);
            _body.radius = Radius;
            _body.height = Height - Skin;
            _body.direction = 1;
            _body.center = Vector3.zero;
            for (int i = 0; i < n; i++)
            {
                var c = _near[i];
                _near[i] = null;
                if (c == _body) continue;
                var t = c.transform;
                if (!Physics.ComputePenetration(_body, at + up * (0.5f * (Height + Skin)), stand, c, t.position, t.rotation, out Vector3 way, out float deep)) continue;
                // Never down through the ground.
                if (Vector3.Dot(way, up) < -0.5f) continue;
                at += way * (deep + 0.001f);
                moved = true;
            }
            if (!moved) break;
        }
        return at;
    }
}
