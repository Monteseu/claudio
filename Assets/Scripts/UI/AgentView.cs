using System;
using System.Collections;
using System.Collections.Generic;
using Claudio.Native;
using UnityEngine;
using UnityEngine.InputSystem;
using DisplayInfo = Claudio.Native.DisplayInfo;

/// <summary>
/// View component for the character model GameObject. It owns pet input,
/// render visibility, character animation, bubble anchoring, lean, and gravity.
/// </summary>
public sealed class AgentView : MonoBehaviour
{
    private const int BodyLayer = 0;
    private const int FaceLayer = 1;
    private const float AnimBlend = 0.15f;
    private const float PetLeanMaxDeg = 10f;
    private const float GravityAccel = 5200f;
    private const float GravityMaxVel = 7000f;

    public Action OnTap;
    public Action OnDoubleClick;
    public Action OnRightClick;
    public Func<bool> BlockTaps;

    [SerializeField] private Transform interactionRoot;

    public bool AnimationReady => _anim != null;
    public bool IsDragging => _down && _moved;

    private IDesktopController _desktop;
    private Camera _cam;
    private Renderer[] _renderers;
    private Vector3 _baseScale = Vector3.one;
    private Quaternion _baseRotation = Quaternion.identity;
    private Component _uniWin;
    private System.Reflection.PropertyInfo _winPosProp;
    private System.Reflection.PropertyInfo _winSizeProp;
    private List<DisplayInfo> _displaysCache;
    private float _displaysCacheAt = -999f;

    private Animator _anim;
    private string _bodyState;
    private string _faceState;
    private Coroutine _bodyOneShot;
    private Coroutine _faceOneShot;

    private bool _hidden;
    private bool _wasWindowDragging;
    private bool _falling;
    private float _fallVel;
    private float _fallTargetCocoaY;

    private bool _down;
    private bool _blockedGesture;
    private Vector2 _downPos;
    private float _downTime;
    private bool _moved;
    private float _lastTapTime;

    public void Initialize(IDesktopController desktop, Camera camera)
    {
        _desktop = desktop;
        _cam = camera != null ? camera : Camera.main;
        if (interactionRoot == null) interactionRoot = transform.parent != null ? transform.parent : transform;

        foreach (var mb in GetComponentsInChildren<MonoBehaviour>(true))
            if (mb != null && mb.GetType().Name == "ModelController") mb.enabled = false;

        foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
        {
            if (mb == null) continue;
            string n = mb.GetType().Name;
            if (n == "UniWindowMoveHandle") mb.enabled = false;
            else if (n == "UniWindowController")
            {
                _uniWin = mb;
                var t = mb.GetType();
                _winPosProp = t.GetProperty("windowPosition");
                _winSizeProp = t.GetProperty("windowSize");
            }
        }

        _renderers = GetComponentsInChildren<Renderer>(true);
        _baseScale = transform.localScale;
        _baseRotation = transform.localRotation;

        InitAnimator(GetComponentInChildren<Animator>(true));
    }

    private void Update()
    {
        var mouse = Mouse.current;
        if (mouse == null) return;
        Vector2 pos = mouse.position.ReadValue();

        if (mouse.leftButton.wasPressedThisFrame)
        {
            _down = true;
            _downPos = pos;
            _downTime = Time.unscaledTime;
            _moved = false;
            _blockedGesture = BlockTaps != null && BlockTaps();
        }

        if (_down && (pos - _downPos).magnitude > 8f) _moved = true;

        if (mouse.leftButton.wasReleasedThisFrame && _down)
        {
            _down = false;
            float dur = Time.unscaledTime - _downTime;
            if (!_blockedGesture && !_moved && dur <= 0.4f && IsOverPet(pos))
            {
                float now = Time.unscaledTime;
                if (now - _lastTapTime <= 0.3f)
                {
                    _lastTapTime = 0f;
                    OnDoubleClick?.Invoke();
                }
                else
                {
                    _lastTapTime = now;
                    OnTap?.Invoke();
                }
            }
        }

        if (mouse.rightButton.wasPressedThisFrame && IsOverPet(pos, allowNativeFilteredClick: true))
            OnRightClick?.Invoke();
    }

    public void ApplyPetScale(float scale)
    {
        transform.localScale = _baseScale * Mathf.Max(0.05f, scale);
    }

    public void SetHidden(bool hidden)
    {
        _hidden = hidden;
        if (_renderers == null) return;
        foreach (var r in _renderers)
            if (r) r.enabled = !_hidden;
    }

    public void UpdateAnimation(bool busy, bool hidden)
    {
        if (_anim == null || hidden) return;
        bool dragging = (_desktop != null && _desktop.IsWindowDragging()) || IsDragging;
        SetBody(dragging ? "Fly" : (busy ? "Lay" : "Idle_A"));
        SetFace(busy ? "Eyes_Excited" : "Eyes_Blink");
    }

    public void LateTick(UIManager ui)
    {
        if (_hidden || _cam == null || _renderers == null || ui == null) return;
        Vector3 head = HeadWorldPosition();
        Vector3 sp = _cam.WorldToScreenPoint(head);
        if (sp.z <= 0f) return;

        bool win = TryWindowRect(out Vector2 winPos, out Vector2 winSize);
        float ppp = (win && winSize.x > 1f) ? Screen.width / winSize.x : 1f;
        float mainH = MainDisplayHeight();
        Vector2 winCenterQuartz = new Vector2(winPos.x + winSize.x * 0.5f, mainH - (winPos.y + winSize.y * 0.5f));
        Rect disp = win ? CurrentDisplayRect(winCenterQuartz) : new Rect(0, 0, Screen.width, Screen.height);

        float dx = 0f;
        if (win)
        {
            float w = (ui.Thought?.Root != null && ui.Thought.Root.rect.width > 1f) ? ui.Thought.Root.rect.width : 380f;
            float petX = winPos.x + sp.x / ppp;
            float roomRightPx = (float)((disp.xMax - petX) * ppp);
            float roomLeftPx = (float)((petX - disp.x) * ppp);
            float half = w * 0.5f + 10f;
            if (roomRightPx < half) dx -= half - roomRightPx;
            if (roomLeftPx < half) dx += half - roomLeftPx;
        }

        float petYtd = 0f;
        bool yOk = false;
        if (win)
        {
            float petCocoaY = winPos.y + sp.y / ppp;
            petYtd = mainH - petCocoaY;
            yOk = true;
        }

        PlaceBubble(ui.Thought?.Root, sp, 48f, true, dx, yOk, petYtd, ppp, disp);
        PlaceBubble(ui.Input?.Root, sp, 8f, true, dx, yOk, petYtd, ppp, disp);
        if (ui.Dots?.Root != null) ui.Dots.Root.position = sp + new Vector3(dx, 10f, 0f);
        if (ui.AttachBar != null && ui.AttachBar.HasItems) ui.AttachBar.SetAnchor(new Vector2(sp.x + dx, sp.y - 40f));

        ApplyPositionLean(winPos, winSize, disp, win);
    }

    public void TickGravity(bool enabled, bool hidden)
    {
        if (_desktop == null) return;
        bool dragging = _desktop.IsWindowDragging();
        if (!dragging && _wasWindowDragging && enabled && !hidden) StartFall();
        if (dragging) _falling = false;
        _wasWindowDragging = dragging;
        if (_falling) StepFall();
    }

    public void OneShotBody(string state)
    {
        if (_anim == null) return;
        if (_bodyOneShot != null) StopCoroutine(_bodyOneShot);
        _bodyOneShot = StartCoroutine(OneShot(state, BodyLayer));
    }

    public void OneShotFace(string state)
    {
        if (_anim == null) return;
        if (_faceOneShot != null) StopCoroutine(_faceOneShot);
        _faceOneShot = StartCoroutine(OneShot(state, FaceLayer));
    }

    public void Dispose()
    {
        OnTap = null;
        OnDoubleClick = null;
        OnRightClick = null;
        BlockTaps = null;
    }

    private void InitAnimator(Animator animator)
    {
        _anim = animator;
        if (_anim == null) return;
        if (_anim.layerCount > FaceLayer) _anim.SetLayerWeight(FaceLayer, 1f);
        SetBody("Idle_A");
        SetFace("Eyes_Blink");
    }

    private bool IsOverPet(Vector2 screenPos, bool allowNativeFilteredClick = false)
    {
        if (_cam == null) _cam = Camera.main;
        if (_cam == null) return true;
        if (Physics.Raycast(_cam.ScreenPointToRay(screenPos), out var hit, 1000f))
            return IsInteractionTransform(hit.transform) || IsInsideRendererScreenBounds(screenPos) || allowNativeFilteredClick;
        // In transparent builds, native click-through already filters events to the pet window.
        return true;
    }

    private bool IsInteractionTransform(Transform t)
    {
        if (t == null) return false;
        if (t == transform || t.IsChildOf(transform)) return true;
        return interactionRoot != null && (t == interactionRoot || t.IsChildOf(interactionRoot));
    }

    private bool IsInsideRendererScreenBounds(Vector2 screenPos)
    {
        if (_renderers == null || _renderers.Length == 0 || _cam == null) return false;

        bool has = false;
        Vector2 min = Vector2.zero;
        Vector2 max = Vector2.zero;
        foreach (var r in _renderers)
        {
            if (!r) continue;
            var b = r.bounds;
            Vector3[] corners =
            {
                new Vector3(b.min.x, b.min.y, b.min.z),
                new Vector3(b.min.x, b.min.y, b.max.z),
                new Vector3(b.min.x, b.max.y, b.min.z),
                new Vector3(b.min.x, b.max.y, b.max.z),
                new Vector3(b.max.x, b.min.y, b.min.z),
                new Vector3(b.max.x, b.min.y, b.max.z),
                new Vector3(b.max.x, b.max.y, b.min.z),
                new Vector3(b.max.x, b.max.y, b.max.z),
            };

            foreach (var c in corners)
            {
                Vector3 sp = _cam.WorldToScreenPoint(c);
                if (sp.z <= 0f) continue;
                var p = new Vector2(sp.x, sp.y);
                if (!has)
                {
                    min = p;
                    max = p;
                    has = true;
                }
                else
                {
                    min = Vector2.Min(min, p);
                    max = Vector2.Max(max, p);
                }
            }
        }

        if (!has) return false;
        var rect = Rect.MinMaxRect(min.x - 12f, min.y - 12f, max.x + 12f, max.y + 12f);
        return rect.Contains(screenPos);
    }

    private void SetBody(string state)
    {
        if (_anim == null || state == _bodyState) return;
        _bodyState = state;
        if (_bodyOneShot != null)
        {
            StopCoroutine(_bodyOneShot);
            _bodyOneShot = null;
        }
        _anim.CrossFadeInFixedTime(state, AnimBlend, BodyLayer);
    }

    private void SetFace(string state)
    {
        if (_anim == null || state == _faceState) return;
        _faceState = state;
        if (_faceOneShot != null)
        {
            StopCoroutine(_faceOneShot);
            _faceOneShot = null;
        }
        _anim.CrossFadeInFixedTime(state, AnimBlend, FaceLayer);
    }

    private IEnumerator OneShot(string state, int layer)
    {
        _anim.CrossFadeInFixedTime(state, 0.08f, layer);
        yield return new WaitForSeconds(0.12f);
        float len = _anim.GetCurrentAnimatorStateInfo(layer).length;
        if (len <= 0.05f || len > 10f) len = 1f;
        yield return new WaitForSeconds(len);
        string restore = layer == BodyLayer ? (_bodyState ?? "Idle_A") : (_faceState ?? "Eyes_Blink");
        _anim.CrossFadeInFixedTime(restore, AnimBlend, layer);
        if (layer == BodyLayer) _bodyOneShot = null;
        else _faceOneShot = null;
    }

    private void PlaceBubble(RectTransform root, Vector3 sp, float aboveGap, bool allowFlip,
                             float dx, bool yOk, float petYtd, float ppp, Rect disp)
    {
        if (root == null) return;
        float h = root.rect.height > 1f ? root.rect.height : 60f;
        float x = sp.x + dx;
        float y = sp.y + aboveGap;
        if (yOk && allowFlip)
        {
            float roomAbovePts = petYtd - disp.y;
            float needAbovePts = (aboveGap + h + 10f) / ppp;
            if (roomAbovePts < needAbovePts) y = sp.y - aboveGap - h;
        }
        root.position = new Vector3(x, y, 0f);
    }

    private bool TryWindowRect(out Vector2 pos, out Vector2 size)
    {
        pos = default;
        size = default;
        if (_uniWin == null || _winPosProp == null || _winSizeProp == null) return false;
        try
        {
            pos = (Vector2)_winPosProp.GetValue(_uniWin);
            size = (Vector2)_winSizeProp.GetValue(_uniWin);
        }
        catch
        {
            return false;
        }
        return size.x > 1f && size.y > 1f;
    }

    private void EnsureDisplays()
    {
        if (_displaysCache == null || Time.unscaledTime - _displaysCacheAt > 2f)
        {
            _displaysCache = _desktop.GetDisplays();
            _displaysCacheAt = Time.unscaledTime;
        }
    }

    private float MainDisplayHeight()
    {
        EnsureDisplays();
        if (_displaysCache != null)
        {
            foreach (var d in _displaysCache)
                if (Mathf.Abs((float)d.x) < 1f && Mathf.Abs((float)d.y) < 1f) return (float)d.h;
            if (_displaysCache.Count > 0) return (float)_displaysCache[0].h;
        }
        return Screen.height;
    }

    private Rect CurrentDisplayRect(Vector2 desktopPt)
    {
        EnsureDisplays();
        if (_displaysCache == null || _displaysCache.Count == 0) return new Rect(0, 0, Screen.width, Screen.height);
        foreach (var d in _displaysCache)
        {
            var r = new Rect((float)d.x, (float)d.y, (float)d.w, (float)d.h);
            if (desktopPt.x >= r.x && desktopPt.x <= r.xMax && desktopPt.y >= r.y && desktopPt.y <= r.yMax) return r;
        }
        var f = _displaysCache[0];
        return new Rect((float)f.x, (float)f.y, (float)f.w, (float)f.h);
    }

    private void ApplyPositionLean(Vector2 winPos, Vector2 winSize, Rect disp, bool win)
    {
        float targetDeg = 0f;
        if (win && disp.width > 1f)
        {
            float petCenterX = winPos.x + winSize.x * 0.5f;
            float nx = Mathf.Clamp((petCenterX - (disp.x + disp.width * 0.5f)) / (disp.width * 0.5f), -1f, 1f);
            targetDeg = nx * PetLeanMaxDeg;
        }
        var target = _baseRotation * Quaternion.Euler(0f, targetDeg, 0f);
        transform.localRotation = Quaternion.Slerp(transform.localRotation, target, 1f - Mathf.Exp(-8f * Time.deltaTime));
    }

    private void StartFall()
    {
        _falling = false;
        if (!TryWindowRect(out Vector2 wp, out Vector2 ws) || ws.x <= 1f) return;
        if (!PetScreenExtent(out float petCxPx, out float petFootPx)) return;
        EnsureDisplays();
        if (_displaysCache == null || _displaysCache.Count == 0) return;

        float ppp = Screen.width / ws.x;
        float mainH = MainDisplayHeight();
        float footPts = petFootPx / ppp;
        float feetCocoaY = wp.y + footPts;
        float petCxCocoa = wp.x + petCxPx / ppp;

        Rect petDisp = CurrentDisplayRect(new Vector2(petCxCocoa, mainH - feetCocoaY));
        float floorCocoaY = mainH - (petDisp.y + petDisp.height);
        int ownPid = SafeOwnPid();
        foreach (var w in _desktop.ListWindows())
        {
            if (ownPid != 0 && w.pid == ownPid) continue;
            if (w.w <= 1 || w.h <= 1) continue;
            if (petCxCocoa < w.x || petCxCocoa > w.x + w.w) continue;
            float topCocoa = mainH - (float)w.y;
            if (topCocoa < feetCocoaY - 2f && topCocoa > floorCocoaY) floorCocoaY = topCocoa;
        }

        _fallTargetCocoaY = floorCocoaY - footPts;
        if (wp.y > _fallTargetCocoaY + 1f)
        {
            _falling = true;
            _fallVel = 0f;
            Claudio.Diagnostics.ClaudioLog.Log("gravity", $"falling to {_fallTargetCocoaY:0}");
        }
    }

    private void StepFall()
    {
        if (!TryWindowRect(out Vector2 wp, out _))
        {
            _falling = false;
            return;
        }
        _fallVel = Mathf.Min(GravityMaxVel, _fallVel + GravityAccel * Time.unscaledDeltaTime);
        float ny = wp.y - _fallVel * Time.unscaledDeltaTime;
        if (ny <= _fallTargetCocoaY)
        {
            ny = _fallTargetCocoaY;
            _falling = false;
            OneShotBody("Spin");
        }
        try { _winPosProp.SetValue(_uniWin, new Vector2(wp.x, ny)); }
        catch { _falling = false; }
    }

    private bool PetScreenExtent(out float centerXpx, out float footYpx)
    {
        centerXpx = 0f;
        footYpx = 0f;
        if (_renderers == null || _cam == null) return false;
        bool has = false;
        Bounds b = default;
        foreach (var r in _renderers)
        {
            if (!r) continue;
            if (!has)
            {
                b = r.bounds;
                has = true;
            }
            else b.Encapsulate(r.bounds);
        }
        if (!has) return false;
        centerXpx = _cam.WorldToScreenPoint(b.center).x;
        footYpx = _cam.WorldToScreenPoint(new Vector3(b.center.x, b.min.y, b.center.z)).y;
        return true;
    }

    private static int SafeOwnPid()
    {
        try { return System.Diagnostics.Process.GetCurrentProcess().Id; }
        catch { return 0; }
    }

    private Vector3 HeadWorldPosition()
    {
        bool has = false;
        Bounds b = new Bounds(transform.position, Vector3.zero);
        foreach (var r in _renderers)
        {
            if (!r) continue;
            if (!has)
            {
                b = r.bounds;
                has = true;
            }
            else b.Encapsulate(r.bounds);
        }
        return new Vector3(b.center.x, b.max.y, b.center.z);
    }
}
