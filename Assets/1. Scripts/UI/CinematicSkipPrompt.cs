using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

internal sealed class CinematicSkipPrompt
{
    private readonly GameObject root;
    private readonly Image progress;

    internal CinematicSkipPrompt(Scene scene)
    {
        root = new GameObject("Opening skip prompt", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
        SceneManager.MoveGameObjectToScene(root, scene);
        var canvas = root.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 65;
        var scaler = root.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080);
        scaler.matchWidthOrHeight = .5f;

        var center = new Vector2(.5f, .5f);
        var sprites = GameUiSprites.Shared;
        var pill = GameUi.Child("Hold Space", root.transform, new Vector2(.5f, 0), center,
            new Vector2(0, 86), new Vector2(378, 66));
        GameUi.Picture(pill, sprites.HudPillDim);
        var dial = GameUi.Child("Hold progress", pill, center, center, new Vector2(-151, 0), new Vector2(40, 40));
        GameUi.Picture(dial, sprites.TeamRing).color = new Color(.55f, .58f, .61f);
        progress = GameUi.Picture(GameUi.Child("Fill", dial, center, center, Vector2.zero, dial.sizeDelta), sprites.TeamRing);
        progress.color = GameUi.Yellow;
        progress.type = Image.Type.Filled;
        progress.fillMethod = Image.FillMethod.Radial360;
        progress.fillOrigin = (int)Image.Origin360.Top;
        progress.fillAmount = 0f;
        GameUi.Picture(GameUi.Child("Center", dial, center, center, Vector2.zero, new Vector2(28, 28)), sprites.TeamRing).color = GameUi.Ink;
        GameUi.Label(GameUi.Child("Instruction", pill, center, center, new Vector2(20, 0), new Vector2(300, 58)),
            "스킵하려면 Space 길게 누르기", 24, TextAlignmentOptions.Center).color = Color.white;
    }

    internal void SetProgress(float value) => progress.fillAmount = Mathf.Clamp01(value);
    internal void SetVisible(bool visible) => root.SetActive(visible);
    internal void Close() => Object.Destroy(root);
}
