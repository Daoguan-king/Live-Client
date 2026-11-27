using System;
using System.Collections.Generic;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Movement
{
    /// <summary>
    /// 穿墙。AsmScan 复核：Body::col（public BoxCollider2D）是身体碰撞盒（fld TOTAL=9）；
    ///   Limb 成员表里没有 Collider2D 字段，肢体碰撞盒只能运行时用 GetComponentsInChildren 收集。
    ///   Body::HandleGroundedState 用 col.offset/size/edgeRadius 做 BoxCast，禁用的 Collider2D
    ///   仍然提供这些几何参数（只是不再参与物理），所以穿墙期间着地判定依旧工作。
    /// 还原策略：OnDisable 重新启用所有被关掉的 collider；若玩家位置异常（卡在地形图块里或掉到记录点
    ///   下方很远），按开启时记录的安全位置复位并清零速度——保证不会把角色永久留在墙里或地图外。
    /// </summary>
    public sealed class NoClip : ModuleBase
    {
        private readonly List<Collider2D> _disabled = new List<Collider2D>();
        private Body _target;
        private Vector3 _safe;
        private bool _hasSafe;

        public override string Name => "NoClip";

        public override string DisplayName => L.T("穿墙", "No Clip");

        public override string Description => L.T(
            "关闭玩家所有碰撞体，可穿过地形与墙面。关闭时若发现角色卡在地形里或已掉出地图，会回到开启时的安全位置。",
            "Disables the player's colliders so you can pass through terrain; a recorded safe position is restored if you end up stuck.");

        public override ModuleCategory Category => ModuleCategory.Movement;

        public override void OnEnable()
        {
            Install();
        }

        public override void OnDisable()
        {
            Restore();
        }

        public override void OnUpdate()
        {
            try
            {
                Body body = MovementUtil.PlayerBody;
                if (body == null) return;
                if (_target != body)
                {
                    Restore();
                    Install();
                    return;
                }
                if (_disabled.Count == 0) Install();
            }
            catch (Exception e)
            {
                MovementLog.Once("NoClip.Update", e);
            }
        }

        private void Install()
        {
            Body body = MovementUtil.PlayerBody;
            if (body == null) return;
            _target = body;
            if (!_hasSafe)
            {
                _safe = body.transform.position;
                _hasSafe = true;
            }
            Collider2D[] colliders = body.GetComponentsInChildren<Collider2D>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                Collider2D collider = colliders[i];
                if (collider == null || !collider.enabled) continue;
                collider.enabled = false;
                _disabled.Add(collider);
            }
            Collider2D bodyCollider = body.col;
            if (bodyCollider != null && bodyCollider.enabled && !_disabled.Contains(bodyCollider))
            {
                bodyCollider.enabled = false;
                _disabled.Add(bodyCollider);
            }
            if (_disabled.Count > 0) MovementLog.Info("NoClip on: disabled " + _disabled.Count + " collider(s)");
        }

        private void Restore()
        {
            int count = _disabled.Count;
            for (int i = 0; i < count; i++)
            {
                Collider2D collider = _disabled[i];
                if (collider != null) collider.enabled = true;
            }
            _disabled.Clear();
            try
            {
                Body body = _target != null ? _target : MovementUtil.PlayerBody;
                _target = null;
                if (body == null || !_hasSafe) return;
                Vector2 pos = body.transform.position;
                bool stuck = pos.y < _safe.y - 30f;
                if (!stuck && Physics2D.OverlapPoint(pos, LayerMask.GetMask("Ground")) != null) stuck = true;
                if (!stuck) return;
                body.transform.position = _safe;
                if (body.rb != null) body.rb.velocity = Vector2.zero;
                MovementLog.Info("NoClip off: restored safe position");
            }
            catch (Exception e)
            {
                MovementLog.Once("NoClip.Restore", e);
            }
            finally
            {
                _hasSafe = false;
                if (count > 0) MovementLog.Info("NoClip off: re-enabled " + count + " collider(s)");
            }
        }
    }
}
