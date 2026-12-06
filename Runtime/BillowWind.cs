using UnityEngine;

namespace Billow
{
    /// <summary>The wind that carries smoke (m/s, world space). The game sets it; the gas is blown by it.</summary>
    public static class BillowWind
    {
        public static Vector3 Velocity { get; private set; }

        public static void Set(Vector3 velocity)
        {
            if ((velocity - Velocity).sqrMagnitude < 1e-4f) return;
            Velocity = velocity;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Calm()
        {
            Velocity = Vector3.zero;
        }
    }
}
