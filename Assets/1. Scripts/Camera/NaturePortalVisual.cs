using MoreMountains.Feedbacks;
using UnityEngine;

/// <summary>Local presentation of the final island's replicated portal state.</summary>
public sealed class NaturePortalVisual : MonoBehaviour
{
    [SerializeField] private GameObject ringRoot;
    [SerializeField] private MMF_Player openingFeedback;
    private bool isOpen;
    internal Vector3 FocusPoint => ringRoot.transform.position;

    private void Awake() => ringRoot.SetActive(false);

    public void SetOpen(bool open)
    {
        if (isOpen == open) return;
        isOpen = open;
        ringRoot.SetActive(open);
        if (!open)
        {
            openingFeedback.StopFeedbacks();
            return;
        }

        openingFeedback.Initialization();
        openingFeedback.PlayFeedbacks();
        SFXManager.PlayWorld(SfxCue.Checkpoint, ringRoot.transform.position);
    }
}
