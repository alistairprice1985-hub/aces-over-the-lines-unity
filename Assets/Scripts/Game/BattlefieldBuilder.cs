using System.Collections.Generic;
using UnityEngine;

namespace AcesOverTheLines.Game
{
    // Runtime-constructed WW1 front line — the "lines" of the title. Two
    // opposing trench systems running along the X axis with a cratered
    // no-man's land between them, built entirely from scaled primitives
    // and runtime materials in the project's no-asset style.
    //
    // Layout (world space, front line along X at z = 0):
    //   z > 0  friendly side — two trench lines at frontLineZ and
    //          frontLineZ + supportLineOffset
    //   z < 0  enemy side — mirrored
    //   |z| < frontLineZ  no-man's land: mud strip + crater field
    //
    // Everything is visual only: colliders are stripped so aircraft and
    // bullets interact with the flat Terrain-layer ground beneath, not
    // with berm decorations. Layout is deterministic from `seed` so two
    // machines build the identical battlefield.
    public class BattlefieldBuilder : MonoBehaviour
    {
        [SerializeField] int seed = 1916;
        [SerializeField] float extentX = 4000f;          // half-length of the front
        [SerializeField] float frontLineZ = 180f;        // forward trench distance from centre
        [SerializeField] float supportLineOffset = 120f; // support trench behind the forward one
        [SerializeField] int craterCount = 70;

        static readonly Color MUD        = new Color(0.33f, 0.27f, 0.20f);
        static readonly Color TRENCH     = new Color(0.16f, 0.13f, 0.10f);
        static readonly Color CRATER     = new Color(0.22f, 0.18f, 0.14f);

        void Awake()
        {
            var rng = new System.Random(seed);

            // No-man's land mud strip. Slightly above the ground plane to
            // avoid z-fighting; thin enough to read as churned earth.
            var strip = MakeVisual(PrimitiveType.Cube, "NoMansLand", MUD);
            strip.transform.localPosition = new Vector3(0f, 0.5f, 0f);
            strip.transform.localScale = new Vector3(extentX * 2f, 1f, frontLineZ * 2f);

            // Four trench lines: forward + support on each side.
            BuildTrenchLine(rng, "Trench_Friendly_Front",   +frontLineZ);
            BuildTrenchLine(rng, "Trench_Friendly_Support", +frontLineZ + supportLineOffset);
            BuildTrenchLine(rng, "Trench_Enemy_Front",      -frontLineZ);
            BuildTrenchLine(rng, "Trench_Enemy_Support",    -(frontLineZ + supportLineOffset));

            // Crater field in no-man's land.
            foreach (var c in CraterLayout(seed, craterCount, extentX, frontLineZ))
            {
                var crater = MakeVisual(PrimitiveType.Cylinder, "Crater", CRATER);
                crater.transform.localPosition = new Vector3(c.x, 0.7f, c.z);
                crater.transform.localScale = new Vector3(c.y, 0.15f, c.y);   // c.y carries the diameter
            }
        }

        void BuildTrenchLine(System.Random rng, string name, float z)
        {
            var parent = new GameObject(name);
            parent.transform.SetParent(transform, worldPositionStays: false);
            foreach (var seg in TrenchSegments(rng.Next(), extentX, z))
            {
                var piece = MakeVisual(PrimitiveType.Cube, "Seg", TRENCH, parent.transform);
                piece.transform.localPosition = new Vector3(seg.x, 0.8f, seg.z);
                piece.transform.localScale = new Vector3(seg.y, 1.2f, 7f);    // seg.y carries the length
            }
        }

        GameObject MakeVisual(PrimitiveType type, string name, Color color, Transform parent = null)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            go.transform.SetParent(parent != null ? parent : transform, worldPositionStays: false);
            // Visual only — never a physics or bullet target.
            var collider = go.GetComponent<Collider>();
            if (collider != null) Destroy(collider);
            var rend = go.GetComponent<MeshRenderer>();
            if (rend != null)
            {
                var shader = Shader.Find("Universal Render Pipeline/Lit");
                if (shader == null) shader = Shader.Find("Universal Render Pipeline/Unlit");
                if (shader != null)
                {
                    var mat = new Material(shader);
                    mat.SetColor("_BaseColor", color);
                    mat.color = color;
                    rend.material = mat;
                }
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            return go;
        }

        // ============================================================
        // Pure layout helpers — deterministic and Unity-lifecycle-free
        // so EditMode tests can pin the battlefield geometry.
        // ============================================================

        // Trench segments along X at base offset z. Returns (x, length, z)
        // triples — z jitters segment-to-segment to suggest the zigzag
        // traverses of a real trench system. Deterministic per seed.
        public static List<Vector3> TrenchSegments(int seed, float extentX, float z)
        {
            var rng = new System.Random(seed);
            var segments = new List<Vector3>();
            const float segmentLength = 90f;
            const float gap = 14f;
            float x = -extentX;
            while (x + segmentLength <= extentX)
            {
                float jitterZ = (float)(rng.NextDouble() * 2.0 - 1.0) * 12f;
                segments.Add(new Vector3(x + segmentLength * 0.5f, segmentLength, z + jitterZ));
                x += segmentLength + gap;
            }
            return segments;
        }

        // Crater positions/diameters inside no-man's land: (x, diameter, z).
        // Deterministic per seed; every crater lies strictly between the
        // forward trench lines.
        public static List<Vector3> CraterLayout(int seed, int count, float extentX, float frontLineZ)
        {
            var rng = new System.Random(seed * 31 + 7);
            var craters = new List<Vector3>(count);
            for (int i = 0; i < count; i++)
            {
                float x = (float)(rng.NextDouble() * 2.0 - 1.0) * extentX;
                float zBand = frontLineZ - 20f;
                float z = (float)(rng.NextDouble() * 2.0 - 1.0) * zBand;
                float diameter = 8f + (float)rng.NextDouble() * 16f;
                craters.Add(new Vector3(x, diameter, z));
            }
            return craters;
        }
    }
}
