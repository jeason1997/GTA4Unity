using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace IVUnity.ECS.GameMode
{
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    public partial class FlyingCameraInputSystem : SystemBase
    {
        private bool captured;
        private EntityQuery flyingQuery;
        private int moveFinger = -1;
        private int lookFinger = -1;
        private Vector2 moveOrigin;

        protected override void OnCreate()
        {
            RequireForUpdate<FlyingCameraTag>();
            RequireForUpdate<Possessed>();

            flyingQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<Possessed, FlyingCameraTag, FlyingCameraInput, FlyingCameraSettings>()
                .Build(EntityManager);
        }

        protected override void OnUpdate()
        {
            if (UI.SettingsMenu.BlocksGameplay)
            {
                moveFinger = lookFinger = -1;
                if (!flyingQuery.IsEmpty) EntityManager.SetComponentData(flyingQuery.GetSingletonEntity(), default(FlyingCameraInput));
                return;
            }
            if (Input.touchCount > 0 || moveFinger != -1 || lookFinger != -1)
            {
                UpdateTouch();
                return;
            }

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                captured = !captured;
                Cursor.lockState = captured ? CursorLockMode.Locked : CursorLockMode.None;
                Cursor.visible = !captured;
            }

            if (Input.GetMouseButtonDown(1) && !captured)
            {
                captured = true;
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }

            if (flyingQuery.IsEmpty) return;
            Entity e = flyingQuery.GetSingletonEntity();

            float scroll = Input.GetAxis("Mouse ScrollWheel");
            var settings = EntityManager.GetComponentData<FlyingCameraSettings>(e);

            if (Mathf.Abs(scroll) > 0.001f)
            {
                settings.MoveSpeed = Mathf.Clamp(settings.MoveSpeed + scroll * 100f, 1f, 500f);
                EntityManager.SetComponentData(e, settings);
            }

            if (!captured)
            {
                EntityManager.SetComponentData(e, default(FlyingCameraInput));
                return;
            }

            float2 move = float2.zero;
            if (Input.GetKey(KeyCode.W)) move.y += 1f;
            if (Input.GetKey(KeyCode.S)) move.y -= 1f;
            if (Input.GetKey(KeyCode.D)) move.x += 1f;
            if (Input.GetKey(KeyCode.A)) move.x -= 1f;

            float vert = 0f;
            if (Input.GetKey(KeyCode.E)) vert += 1f;
            if (Input.GetKey(KeyCode.Q)) vert -= 1f;

            float speedMul = 1f;
            if (Input.GetKey(KeyCode.LeftShift)) speedMul = 3f;
            if (Input.GetKey(KeyCode.LeftControl)) speedMul = 0.25f;

            EntityManager.SetComponentData(e, new FlyingCameraInput
            {
                MoveDelta = move,
                LookDelta = new float2(Input.GetAxisRaw("Mouse X"), Input.GetAxisRaw("Mouse Y")),
                VerticalInput = vert,
                SpeedMultiplier = speedMul,
            });
        }
        private void UpdateTouch()
        {
            if (flyingQuery.IsEmpty) return;

            float screenHeight = Mathf.Max(1, Screen.height);
            var input = new FlyingCameraInput { SpeedMultiplier = 1f };
            for (int i = 0; i < Input.touchCount; i++)
            {
                Touch touch = Input.GetTouch(i);
                if (touch.phase == TouchPhase.Began)
                {
                    if (UI.SettingsMenu.HitsOpenButton(touch.position)) continue;
                    if (touch.position.x < Screen.width * 0.5f && moveFinger == -1)
                    {
                        moveFinger = touch.fingerId;
                        moveOrigin = touch.position;
                    }
                    else if (touch.position.x >= Screen.width * 0.5f && lookFinger == -1)
                    {
                        lookFinger = touch.fingerId;
                    }
                }

                bool released = touch.phase == TouchPhase.Ended || touch.phase == TouchPhase.Canceled;
                if (touch.fingerId == moveFinger)
                {
                    if (released) moveFinger = -1;
                    else
                    {
                        Vector2 move = Vector2.ClampMagnitude((touch.position - moveOrigin) / (screenHeight * 0.12f), 1f);
                        input.MoveDelta = new float2(move.x, move.y);
                    }
                }
                else if (touch.fingerId == lookFinger)
                {
                    if (released) lookFinger = -1;
                    else if (touch.phase == TouchPhase.Moved)
                    {
                        Vector2 look = touch.deltaPosition * (180f / screenHeight);
                        input.LookDelta = new float2(look.x, look.y);
                    }
                }
            }

            EntityManager.SetComponentData(flyingQuery.GetSingletonEntity(), input);
        }
    }
}
