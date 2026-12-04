using UnityEngine;

/// <summary>회전면에 닿아 있는 동안 최초 타격만 허용하는 Deathrun 회전 해머.</summary>
[DisallowMultipleComponent]
public sealed class RotatingHammer : MonoBehaviour
{
    internal bool StruckDuringContact { get; set; }
}
