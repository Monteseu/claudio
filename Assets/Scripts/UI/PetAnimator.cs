using System.Collections;
using UnityEngine;

namespace Claudio.UI
{
    /// <summary>
    /// Drives the pet's Animator from agent state. Two layers:
    ///   Base Layer (0): Idle_A (idle), Fly (dragging), Lay (working), Spin (click, one-shot).
    ///   Shapekey  (1): Eyes_Blink (idle), Eyes_Excited (working), Eyes_Trauma (error, one-shot).
    /// States are played directly by name (CrossFadeInFixedTime), so no transitions are needed.
    /// One-shots play over the current looping state and auto-return when finished.
    /// </summary>
    public class PetAnimator : MonoBehaviour
    {
        private const int Body = 0, Face = 1;
        private const float Blend = 0.15f;

        private Animator _anim;
        private string _bodyState, _faceState;
        private Coroutine _bodyOneShot, _faceOneShot;

        public void Init(Animator anim)
        {
            _anim = anim;
            if (_anim == null) return;
            if (_anim.layerCount > Face) _anim.SetLayerWeight(Face, 1f); // ensure the face layer shows
            SetBody("Idle_A");
            SetFace("Eyes_Blink");
        }

        public bool Ready => _anim != null;

        /// <summary>Set the persistent (looping) body state; no-op if unchanged.</summary>
        public void SetBody(string state)
        {
            if (_anim == null || state == _bodyState) return;
            _bodyState = state;
            if (_bodyOneShot != null) { StopCoroutine(_bodyOneShot); _bodyOneShot = null; }
            _anim.CrossFadeInFixedTime(state, Blend, Body);
        }

        /// <summary>Set the persistent (looping) face state; no-op if unchanged.</summary>
        public void SetFace(string state)
        {
            if (_anim == null || state == _faceState) return;
            _faceState = state;
            if (_faceOneShot != null) { StopCoroutine(_faceOneShot); _faceOneShot = null; }
            _anim.CrossFadeInFixedTime(state, Blend, Face);
        }

        public void OneShotBody(string state)
        {
            if (_anim == null) return;
            if (_bodyOneShot != null) StopCoroutine(_bodyOneShot);
            _bodyOneShot = StartCoroutine(OneShot(state, Body));
        }

        public void OneShotFace(string state)
        {
            if (_anim == null) return;
            if (_faceOneShot != null) StopCoroutine(_faceOneShot);
            _faceOneShot = StartCoroutine(OneShot(state, Face));
        }

        private IEnumerator OneShot(string state, int layer)
        {
            _anim.CrossFadeInFixedTime(state, 0.08f, layer);
            yield return new WaitForSeconds(0.12f); // let the transition land so length is the one-shot's
            float len = _anim.GetCurrentAnimatorStateInfo(layer).length;
            if (len <= 0.05f || len > 10f) len = 1f; // fallback for weird/looping clips
            yield return new WaitForSeconds(len);
            string restore = layer == Body ? (_bodyState ?? "Idle_A") : (_faceState ?? "Eyes_Blink");
            _anim.CrossFadeInFixedTime(restore, Blend, layer);
            if (layer == Body) _bodyOneShot = null; else _faceOneShot = null;
        }
    }
}
