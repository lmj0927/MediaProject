using UnityEngine;

public class SeatedConversation : MonoBehaviour
{
    [SerializeField] private Transform head;
    [SerializeField] private Transform forearm;
    [SerializeField] private bool speaksSecond;

    private Quaternion headRest;
    private Quaternion armRest;
    private Transform hand;
    private Quaternion handRest;
    private Vector3 wristRollAxis;
    private Transform spine;
    private Quaternion spineRest;
    private Vector3 spineUp;
    private Vector3 spineRight;
    private Vector3 headUp;
    private Vector3 headAxis;
    private Vector3 armAxis;

    private void Awake()
    {
        // Both title display rigs use Spine / neck / Head.
        spine = head.parent.parent;
        spineRest = spine.localRotation;
        spineUp = spine.parent.InverseTransformDirection(Vector3.up);
        spineRight = spine.parent.InverseTransformDirection(transform.right);
        headUp = head.parent.InverseTransformDirection(Vector3.up);
        headRest = head.localRotation;
        armRest = forearm.localRotation;
        hand = forearm.Find(speaksSecond ? "RightHand" : "LeftHand");
        handRest = hand.localRotation;
        wristRollAxis = forearm.InverseTransformDirection(hand.position - forearm.position).normalized;
        headAxis = head.parent.InverseTransformDirection(transform.right);
        armAxis = forearm.parent.InverseTransformDirection(transform.right);
    }

    private void Update()
    {
        float t = Mathf.Repeat(Time.timeSinceLevelLoad, 19f);
        float ownCue = t - (speaksSecond ? 12.1f : 4.3f);
        float replyCue = t - (speaksSecond ? 5.2f : 12.8f);
        float gaze = Mathf.Max(Glance(ownCue, 2.2f), Glance(replyCue, 1.5f));
        float lean = Mathf.Max(Glance(ownCue - .24f, 2.2f), Glance(replyCue - .24f, 1.5f));
        float side = speaksSecond ? 1f : -1f;
        float breath = Mathf.Sin(Time.timeSinceLevelLoad * (speaksSecond ? 1.35f : 1.58f) + side);

        // The authored seated pose already faces inward. Unwind it to look ahead.
        spine.localRotation = Quaternion.AngleAxis(side * Mathf.Lerp(-13f, 3f, lean), spineUp)
            * Quaternion.AngleAxis(.9f * breath + 1.8f * lean, spineRight) * spineRest;
        float nod = Glance(replyCue - .58f, .45f) * 4.5f;
        head.localRotation = Quaternion.AngleAxis(side * Mathf.Lerp(-28f, 9f, gaze), headUp)
            * Quaternion.AngleAxis(nod - .6f * breath, headAxis) * headRest;
        float gesture = (speaksSecond ? -19f : -24f) * Glance(ownCue - .25f, .85f);
        forearm.localRotation = Quaternion.AngleAxis(gesture, armAxis) * armRest;
        float roll = side * 15f * Glance(ownCue - .44f, .92f);
        hand.localRotation = Quaternion.AngleAxis(roll, wristRollAxis) * handRest;
    }

    private static float Glance(float time, float release)
    {
        float enter = Mathf.SmoothStep(0f, 1f, time / .55f);
        float leave = Mathf.SmoothStep(0f, 1f, (time - release) / .85f);
        return enter * (1f - leave);
    }
}
