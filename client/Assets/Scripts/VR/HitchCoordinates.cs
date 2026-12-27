using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Hitch.VR
{
    /// <summary>
    /// Coordinate conversions between MuJoCo (right-handed: +X forward, +Y left, +Z up)
    /// and Unity (left-handed: +Z forward, -X left, +Y up).
    /// </summary>
    public static class HitchCoordinates
    {
        public static Vector3 ToUnity(Vector3 p) => new Vector3(-p.y, p.z, p.x);

        public static Vector3 ToMuJoCo(Vector3 p) => new Vector3(p.z, -p.x, p.y);

        public static Quaternion ToUnity(float w, float x, float y, float z) =>
            new Quaternion(y, -z, -x, w).normalized;

        public static Vector3 BoxScale(Vector3 mujocoHalfExtents) =>
            new Vector3(2f * mujocoHalfExtents.y, 2f * mujocoHalfExtents.z, 2f * mujocoHalfExtents.x);

        public static Vector3 ReadVector3(JToken array, int offset = 0) =>
            ToUnity(new Vector3((float)array[offset], (float)array[offset + 1], (float)array[offset + 2]));

        public static Vector3 ReadRawVector3(JToken array, int offset = 0) =>
            new Vector3((float)array[offset], (float)array[offset + 1], (float)array[offset + 2]);

        public static Quaternion ReadQuat(JToken array, int offset = 0) =>
            ToUnity((float)array[offset], (float)array[offset + 1], (float)array[offset + 2], (float)array[offset + 3]);

        public static Color ReadColor(JToken array) =>
            new Color((float)array[0], (float)array[1], (float)array[2], (float)array[3]);
    }
}
