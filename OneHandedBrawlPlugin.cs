using System;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using GorillaLocomotion;
using GorillaNetworking;
using HarmonyLib;
using UnityEngine;
using UnityEngine.XR;

namespace OneHandedBrawl
{
    [DefaultExecutionOrder(-100)]
    [BepInPlugin(Guid, Name, Version)]
    public class OneHandedBrawlPlugin : BaseUnityPlugin
    {
        public const string Guid = "com.zenitle.onehandedbrawl";
        public const string Name = "OneHandedBrawl";
        public const string Version = "1.0.0";

        private const float PullTimeSeconds = 1.5f;
        private const float PressThreshold = 0.4f;
        private const float ReleaseThreshold = 0.3f;
        private const float EquipDelay = 1.25f;
        private const float AlreadyWornWaitDelay = 4f;
        private const float EquipRetryDelay = 2f;
        private const float MinPullOffset = 0.02f;
        private const float DefaultGrabRadius = 0.15f;
        private const float DefaultProjectileRadius = 0.025f;
        private const float BodyMargin = 0.22f;

        private static OneHandedBrawlPlugin instance;

        private ConfigEntry<bool> cfgEnabled;

        private Harmony harmony;
        private FieldInfo dummyRadiusField;
        private FieldInfo dummyProjectileField;
        private FieldInfo disableLineRendererField;
        private FieldInfo projectilePrefabField;
        private Slingshot radiusSource;
        private bool radiusResolved;
        private float projectileRadius = DefaultProjectileRadius;

        private int activeSide = -1;
        private float activeSince;
        private float lastEquipAttempt = -1000f;
        private VRRig rig;
        private Slingshot slingshot;
        private bool controlling;
        private bool firing;
        private bool launchEvaluated;
        private bool launchPatchesReady;

        private VRMap offHandMap;
        private Transform savedOverride;
        private bool savedRestPose;
        private Vector3 savedLocalPosition;
        private Quaternion savedLocalRotation;
        private GameObject pullAnchor;
        private bool drawing;
        private bool triggerLatched;
        private float drawStartTime;
        private float drawProgress;
        private Quaternion anchorRotation;
        private float nextErrorLogTime;
        private float nextBandLogTime;

        private void Awake()
        {
            instance = this;
            cfgEnabled = Config.Bind("General", "Enabled", true, "Turn the mod on or off.");

            dummyRadiusField = AccessTools.Field(typeof(Slingshot), "dummyProjectileColliderRadius");
            dummyProjectileField = AccessTools.Field(typeof(Slingshot), "dummyProjectile");
            disableLineRendererField = AccessTools.Field(typeof(Slingshot), "disableLineRenderer");
            projectilePrefabField = AccessTools.Field(typeof(ProjectileWeapon), "projectilePrefab");

            ApplyPatches();
            Logger.LogInfo("OneHandedBrawl by zenitle loaded.");
        }

        private void OnDestroy()
        {
            try
            {
                Deactivate();
            }
            catch (Exception ex)
            {
                Logger.LogWarning("Cleanup failed: " + ex.Message);
            }

            if (harmony != null)
            {
                try
                {
                    harmony.UnpatchSelf();
                }
                catch (Exception)
                {
                }
                harmony = null;
            }

            if (instance == this)
            {
                instance = null;
            }
        }

        private void ApplyPatches()
        {
            try
            {
                harmony = new Harmony(Guid);
                bool sharedPatched = PatchMethod(AccessTools.Method(typeof(Slingshot), "LateUpdateShared"), "BeforeSlingshotShared", "AfterSlingshotShared", false);
                bool releasePatched = PatchMethod(AccessTools.Method(typeof(Slingshot), "OnRelease"), "BeforeSlingshotRelease", null, false);
                bool positionPatched = PatchMethod(AccessTools.Method(typeof(Slingshot), "GetLaunchPosition", new Type[0]), null, "AfterSlingshotLaunchPosition", false);
                bool velocityPatched = PatchMethod(AccessTools.Method(typeof(Slingshot), "GetLaunchVelocity", new Type[0]), null, "AfterSlingshotLaunchVelocity", false);
                bool rigPatched = PatchMethod(AccessTools.Method(typeof(VRRig), "PostTick"), null, "AfterRigPostTick", false);
                launchPatchesReady = sharedPatched && releasePatched && positionPatched && velocityPatched && rigPatched;
                if (!launchPatchesReady)
                {
                    Logger.LogError("OneHandedBrawl could not patch the slingshot methods. The mod stays off until the game version matches.");
                }

                Type handlerType = AccessTools.TypeByName("ConnectedControllerHandler");
                MethodInfo handlerLateUpdate = handlerType != null ? AccessTools.Method(handlerType, "LateUpdate", new Type[0]) : null;
                PatchMethod(handlerLateUpdate, null, "AfterControllerHandler", true);
            }
            catch (Exception ex)
            {
                launchPatchesReady = false;
                Logger.LogWarning("Patch setup failed: " + ex.Message);
            }
        }

        private bool PatchMethod(MethodInfo original, string prefixName, string postfixName, bool optional)
        {
            if (original == null)
            {
                if (!optional)
                {
                    Logger.LogWarning("Couldn't find a game method needed by OneHandedBrawl.");
                }
                return false;
            }

            try
            {
                HarmonyMethod prefix = null;
                HarmonyMethod postfix = null;
                BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;

                if (prefixName != null)
                {
                    MethodInfo prefixMethod = typeof(OneHandedBrawlPlugin).GetMethod(prefixName, flags);
                    if (prefixMethod != null)
                    {
                        prefix = new HarmonyMethod(prefixMethod);
                    }
                }

                if (postfixName != null)
                {
                    MethodInfo postfixMethod = typeof(OneHandedBrawlPlugin).GetMethod(postfixName, flags);
                    if (postfixMethod != null)
                    {
                        postfix = new HarmonyMethod(postfixMethod);
                    }
                }

                if (prefix == null && postfix == null)
                {
                    Logger.LogWarning("Could not find a patch method for " + original.Name + ".");
                    return false;
                }

                harmony.Patch(original, prefix, postfix);
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogWarning("Could not patch " + original.Name + ": " + ex.Message);
                return false;
            }
        }

        private static void BeforeSlingshotShared(Slingshot __instance)
        {
            OneHandedBrawlPlugin plugin = instance;
            if (plugin == null || !plugin.drawing || plugin.pullAnchor == null)
            {
                return;
            }

            if (__instance != null && __instance == plugin.slingshot)
            {
                __instance.drawingHand = plugin.pullAnchor;
            }
        }

        private static bool BeforeSlingshotRelease(Slingshot __instance, GameObject releasingHand)
        {
            OneHandedBrawlPlugin plugin = instance;
            if (plugin == null || !plugin.controlling || plugin.slingshot == null || __instance != plugin.slingshot)
            {
                return true;
            }

            if (plugin.drawing && plugin.pullAnchor != null && releasingHand == plugin.pullAnchor)
            {
                return true;
            }

            return false;
        }

        private static void AfterSlingshotShared(Slingshot __instance)
        {
            OneHandedBrawlPlugin plugin = instance;
            if (plugin != null)
            {
                plugin.AlignBandToAnchor(__instance);
            }
        }

        private static void AfterSlingshotLaunchPosition(Slingshot __instance, ref Vector3 __result)
        {
            OneHandedBrawlPlugin plugin = instance;
            if (plugin == null || !plugin.firing || plugin.slingshot == null || __instance != plugin.slingshot)
            {
                return;
            }

            plugin.launchEvaluated = true;
            __result = plugin.ComputeLaunchPosition();
        }

        private static void AfterSlingshotLaunchVelocity(Slingshot __instance, ref Vector3 __result)
        {
            OneHandedBrawlPlugin plugin = instance;
            if (plugin == null || !plugin.firing || plugin.slingshot == null || __instance != plugin.slingshot)
            {
                return;
            }

            __result = plugin.ComputeLaunchVelocity();
        }

        private static void AfterRigPostTick(VRRig __instance)
        {
            OneHandedBrawlPlugin plugin = instance;
            if (plugin != null)
            {
                plugin.PinOffHand(__instance);
            }
        }

        private static void AfterControllerHandler()
        {
            OneHandedBrawlPlugin plugin = instance;
            if (plugin != null)
            {
                plugin.PinOffHand(null);
            }
        }

        private void PinOffHand(VRRig onlyRig)
        {
            if (!drawing || pullAnchor == null || rig == null || offHandMap == null)
            {
                return;
            }

            if (onlyRig != null && onlyRig != rig)
            {
                return;
            }

            Transform target = offHandMap.rigTarget;
            if (target == null)
            {
                return;
            }

            Transform anchorTransform = pullAnchor.transform;
            target.SetPositionAndRotation(anchorTransform.position, anchorTransform.rotation);
        }

        private void LateUpdate()
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                LogWarningThrottled("OneHandedBrawl update error: " + ex);
            }
        }

        private void LogWarningThrottled(string message)
        {
            if (Time.time >= nextErrorLogTime)
            {
                nextErrorLogTime = Time.time + 5f;
                Logger.LogWarning(message);
            }
        }

        private void Tick()
        {
            if (!cfgEnabled.Value || !launchPatchesReady)
            {
                if (activeSide != -1)
                {
                    Deactivate();
                }
                return;
            }

            GorillaTagger tagger = GorillaTagger.Instance;
            if (tagger == null || tagger.offlineVRRig == null)
            {
                if (activeSide != -1)
                {
                    Deactivate();
                }
                return;
            }

            bool inPaintbrawl = GorillaGameManager.instance is GorillaPaintbrawlManager;
            InputDevice leftDevice = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
            InputDevice rightDevice = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
            bool leftValid = leftDevice.isValid;
            bool rightValid = rightDevice.isValid;

            if (!inPaintbrawl || leftValid == rightValid)
            {
                if (activeSide != -1)
                {
                    Deactivate();
                }
                return;
            }

            int side = leftValid ? 0 : 1;
            VRRig localRig = tagger.offlineVRRig;

            if (activeSide != -1 && (activeSide != side || rig != localRig))
            {
                Deactivate();
            }

            if (activeSide == -1)
            {
                activeSide = side;
                activeSince = Time.time;
                rig = localRig;
                triggerLatched = false;
            }

            InputDevice activeDevice = side == 0 ? leftDevice : rightDevice;
            Slingshot found = FindLocalSlingshot(rig);

            if (found == null)
            {
                if (slingshot != null || controlling || drawing)
                {
                    ReleaseControlledSlingshot();
                }
                TryEnsureSlingshot();
                return;
            }

            if (found != slingshot)
            {
                ReleaseControlledSlingshot();
                slingshot = found;
                controlling = true;
            }
            else if (!controlling)
            {
                controlling = true;
            }

            if (!IsHeldByConnectedHand(slingshot))
            {
                AcquireSlingshot(slingshot);
                if (!IsHeldByConnectedHand(slingshot))
                {
                    if (drawing)
                    {
                        FinishDraw(false);
                        triggerLatched = false;
                    }
                    return;
                }
            }

            float trigger = ReadTrigger(side, activeDevice);

            if (drawing)
            {
                if (trigger < ReleaseThreshold)
                {
                    triggerLatched = false;
                    FinishDraw(true);
                }
                else
                {
                    UpdateDraw();
                }
            }
            else if (trigger >= PressThreshold)
            {
                if (!triggerLatched)
                {
                    triggerLatched = true;
                    StartDraw();
                }
            }
            else if (trigger < ReleaseThreshold)
            {
                triggerLatched = false;
            }
        }

        private float ReadTrigger(int side, InputDevice device)
        {
            if (ControllerInputPoller.instance != null)
            {
                return ControllerInputPoller.TriggerFloat(side == 0 ? XRNode.LeftHand : XRNode.RightHand);
            }

            float value = 0f;
            if (device.isValid)
            {
                device.TryGetFeatureValue(CommonUsages.trigger, out value);
            }
            return value;
        }

        private static Slingshot FindLocalSlingshot(VRRig localRig)
        {
            if (localRig == null)
            {
                return null;
            }

            BodyDockPositions dock = localRig.myBodyDockPositions;
            if (dock != null && dock.allObjects != null)
            {
                for (int i = 0; i < dock.allObjects.Length; i++)
                {
                    TransferrableObject item = dock.allObjects[i];
                    if (item == null)
                    {
                        continue;
                    }

                    Slingshot candidate = item as Slingshot;
                    if (candidate != null && candidate.IsSpawned && candidate.gameObject.activeInHierarchy && candidate.IsMyItem())
                    {
                        return candidate;
                    }
                }
            }

            ProjectileWeapon weapon = localRig.projectileWeapon;
            Slingshot fallback = weapon as Slingshot;
            if (fallback != null && fallback.IsSpawned && fallback.gameObject.activeInHierarchy && fallback.IsMyItem())
            {
                return fallback;
            }

            return null;
        }

        private TransferrableObject.PositionState HoldingState()
        {
            return activeSide == 1 ? TransferrableObject.PositionState.InRightHand : TransferrableObject.PositionState.InLeftHand;
        }

        private TransferrableObject.ItemStates DrawnState()
        {
            return activeSide == 1 ? TransferrableObject.ItemStates.State3 : TransferrableObject.ItemStates.State2;
        }

        private bool IsHeldByConnectedHand(Slingshot target)
        {
            if (target == null)
            {
                return false;
            }

            EquipmentInteractor interactor = EquipmentInteractor.instance;
            if (interactor == null)
            {
                return false;
            }

            bool right = activeSide == 1;
            TransferrableObject.PositionState wanted = right ? TransferrableObject.PositionState.InRightHand : TransferrableObject.PositionState.InLeftHand;
            if (target.currentState != wanted)
            {
                return false;
            }

            IHoldableObject held = right ? interactor.rightHandHeldEquipment : interactor.leftHandHeldEquipment;
            return object.ReferenceEquals(held, target);
        }

        private void AcquireSlingshot(Slingshot target)
        {
            if (target == null)
            {
                return;
            }

            EquipmentInteractor interactor = EquipmentInteractor.instance;
            if (interactor == null)
            {
                return;
            }

            bool right = activeSide == 1;
            GameObject hand = right ? interactor.rightHand : interactor.leftHand;
            if (hand == null)
            {
                return;
            }

            interactor.ForceDropEquipment(target);
            target.currentState = TransferrableObject.PositionState.OnChest;
            target.itemState = TransferrableObject.ItemStates.State0;
            target.canAutoGrabLeft = true;
            target.canAutoGrabRight = true;
            target.latched = false;
            target.OnGrab(target.grip, hand);
        }

        private void StartDraw()
        {
            if (slingshot == null || rig == null)
            {
                triggerLatched = false;
                return;
            }

            if (!IsHeldByConnectedHand(slingshot))
            {
                triggerLatched = false;
                return;
            }

            VRMap map = activeSide == 1 ? rig.leftHand : rig.rightHand;
            if (map == null || map.rigTarget == null)
            {
                triggerLatched = false;
                return;
            }

            offHandMap = map;
            savedOverride = map.overrideTarget;
            savedLocalPosition = rig.transform.InverseTransformPoint(map.rigTarget.position);
            savedLocalRotation = Quaternion.Inverse(rig.transform.rotation) * map.rigTarget.rotation;
            savedRestPose = true;
            anchorRotation = map.rigTarget.rotation;

            if (pullAnchor == null)
            {
                pullAnchor = new GameObject("OneHandedBrawlPullAnchor");
                pullAnchor.hideFlags = HideFlags.HideAndDontSave;
            }

            drawing = true;
            drawStartTime = Time.time;
            drawProgress = 0f;

            slingshot.currentState = HoldingState();
            slingshot.itemState = DrawnState();

            PlaceAnchor(0f);
            slingshot.drawingHand = pullAnchor;
            map.overrideTarget = pullAnchor.transform;
            PinOffHand(null);
        }

        private void UpdateDraw()
        {
            if (!drawing || slingshot == null || rig == null || offHandMap == null || pullAnchor == null)
            {
                FinishDraw(false);
                return;
            }

            if (!IsHeldByConnectedHand(slingshot))
            {
                AcquireSlingshot(slingshot);
                if (!IsHeldByConnectedHand(slingshot))
                {
                    FinishDraw(false);
                    triggerLatched = false;
                    return;
                }
            }

            drawProgress = Mathf.Clamp01((Time.time - drawStartTime) / PullTimeSeconds);

            slingshot.currentState = HoldingState();
            TransferrableObject.ItemStates drawnState = DrawnState();
            if (slingshot.itemState != drawnState)
            {
                slingshot.itemState = drawnState;
            }

            PlaceAnchor(drawProgress);
            slingshot.drawingHand = pullAnchor;
            offHandMap.overrideTarget = pullAnchor.transform;
            PinOffHand(null);

            if (GorillaTagger.Instance != null)
            {
                float strength = Mathf.Lerp(0.04f, 0.12f, drawProgress);
                GorillaTagger.Instance.StartVibration(activeSide == 0, strength, 0.05f);
            }
        }

        private void FinishDraw(bool fire)
        {
            Slingshot current = slingshot;
            GameObject anchor = pullAnchor;

            try
            {
                if (drawing && fire && current != null && anchor != null)
                {
                    drawProgress = Mathf.Clamp01((Time.time - drawStartTime) / PullTimeSeconds);
                    PlaceAnchor(drawProgress);
                    current.currentState = HoldingState();
                    current.itemState = DrawnState();
                    current.drawingHand = anchor;

                    launchEvaluated = false;
                    firing = true;
                    current.OnRelease(null, anchor);

                    if (!launchEvaluated)
                    {
                        LogWarningThrottled("OneHandedBrawl release did not launch the projectile.");
                    }
                }
            }
            finally
            {
                firing = false;

                if (current != null)
                {
                    TransferrableObject.ItemStates state = current.itemState;
                    if (state == TransferrableObject.ItemStates.State2 || state == TransferrableObject.ItemStates.State3)
                    {
                        current.itemState = TransferrableObject.ItemStates.State0;
                    }
                }

                drawing = false;
                drawProgress = 0f;
                CleanupAnchor();
            }
        }

        private void CleanupAnchor()
        {
            if (offHandMap != null)
            {
                if (savedRestPose && offHandMap.rigTarget != null && rig != null)
                {
                    Vector3 position = rig.transform.TransformPoint(savedLocalPosition);
                    Quaternion rotation = rig.transform.rotation * savedLocalRotation;
                    offHandMap.rigTarget.SetPositionAndRotation(position, rotation);
                }
                offHandMap.overrideTarget = savedOverride;
            }

            savedOverride = null;
            savedRestPose = false;
            offHandMap = null;

            if (pullAnchor != null)
            {
                UnityEngine.Object.Destroy(pullAnchor);
                pullAnchor = null;
            }
        }

        private float GetSlingshotScale()
        {
            if (slingshot == null || slingshot.transform == null)
            {
                return 1f;
            }

            float scale = Mathf.Abs(slingshot.transform.lossyScale.x);
            if (scale < 0.0001f || float.IsNaN(scale))
            {
                return 1f;
            }
            return scale;
        }

        private float GetGrabRadius()
        {
            if (EquipmentInteractor.instance != null && EquipmentInteractor.instance.grabRadius > 0f)
            {
                return EquipmentInteractor.instance.grabRadius;
            }
            return DefaultGrabRadius;
        }

        private Vector3 ComputeLaunchPosition()
        {
            if (slingshot == null)
            {
                return Vector3.zero;
            }

            if (slingshot.centerOrigin != null)
            {
                return slingshot.centerOrigin.position;
            }

            if (pullAnchor != null)
            {
                return pullAnchor.transform.position;
            }

            return slingshot.transform.position;
        }

        private Vector3 ComputeLaunchVelocity()
        {
            if (slingshot == null || slingshot.centerOrigin == null)
            {
                return Vector3.zero;
            }

            float scale = GetSlingshotScale();
            float spring = slingshot.springConstant;
            float maxDraw = Mathf.Max(slingshot.maxDraw, 0f);
            float pull = MinPullOffset + Mathf.Clamp01(drawProgress) * maxDraw;
            float speed = Mathf.Min(spring * maxDraw, pull * spring) * scale;

            Vector3 velocity = GetAimDirection() * speed;
            if (GTPlayer.Instance != null)
            {
                velocity += GTPlayer.Instance.AveragedVelocity;
            }
            return velocity;
        }

        private float GetHandOffset(Slingshot target)
        {
            return (GetGrabRadius() - GetProjectileRadius(target)) * GetSlingshotScale();
        }

        private void AlignBandToAnchor(Slingshot target)
        {
            if (!drawing || pullAnchor == null || target == null || target.centerOrigin == null || !target.IsSpawned)
            {
                return;
            }

            TransferrableObject.ItemStates state = target.itemState;
            if (state != TransferrableObject.ItemStates.State2 && state != TransferrableObject.ItemStates.State3)
            {
                return;
            }

            if (target != slingshot)
            {
                if (!target.IsMyItem() || target.currentState != HoldingState() || state != DrawnState())
                {
                    return;
                }
            }

            Vector3 origin = target.centerOrigin.position;
            Vector3 anchorPosition = pullAnchor.transform.position;
            float handOffset = GetHandOffset(target);
            float scale = GetSlingshotScale();
            Vector3 toOrigin = origin - anchorPosition;
            Vector3 bandEnd = toOrigin.sqrMagnitude > 0.000001f ? anchorPosition + toOrigin.normalized * handOffset : origin;

            if (Time.time >= nextBandLogTime)
            {
                nextBandLogTime = Time.time + 3f;
                Vector3 pullDirection = anchorPosition - origin;
                Vector3 aim = GetAimDirection();
                float maxTravel = GetMaxTravel(origin, -aim, handOffset, scale);
                string maxTravelText = maxTravel < 100f ? maxTravel.ToString("F2") : "none";
                float nativeBandError = target.center != null ? Vector3.Distance(target.center.position, bandEnd) : -1f;
                Logger.LogInfo("OneHandedBrawl pull. Direction: " + pullDirection.normalized.ToString("F2") + ", length: " + pullDirection.magnitude.ToString("F2") + ", aim: " + aim.ToString("F2") + ", max travel: " + maxTravelText + ", native band error: " + nativeBandError.ToString("F3") + ".");
            }

            if (target.center != null)
            {
                target.center.position = bandEnd;
            }

            if (dummyProjectileField != null)
            {
                GameObject dummy = dummyProjectileField.GetValue(target) as GameObject;
                if (dummy != null)
                {
                    dummy.transform.position = bandEnd;
                    Vector3 look = origin - bandEnd;
                    if (look.sqrMagnitude > 0.000001f)
                    {
                        dummy.transform.rotation = Quaternion.LookRotation(look, Vector3.up);
                    }
                }
            }

            if (disableLineRendererField != null && (bool)disableLineRendererField.GetValue(target))
            {
                return;
            }

            if (target.elasticLeft != null && target.leftArm != null)
            {
                target.elasticLeft.SetPosition(0, target.leftArm.position);
                target.elasticLeft.SetPosition(1, bandEnd);
            }

            if (target.elasticRight != null && target.rightArm != null)
            {
                target.elasticRight.SetPosition(0, target.rightArm.position);
                target.elasticRight.SetPosition(1, bandEnd);
            }
        }

        private Vector3 GetAimDirection()
        {
            Vector3 aim = Vector3.zero;
            if (slingshot != null && slingshot.centerOrigin != null)
            {
                aim = slingshot.centerOrigin.TransformDirection(0f, -1f, 0f);
            }

            if (aim.sqrMagnitude < 0.0001f && slingshot != null && slingshot.transform != null)
            {
                aim = slingshot.transform.TransformDirection(0f, -1f, 0f);
            }

            if (aim.sqrMagnitude < 0.0001f)
            {
                return Vector3.forward;
            }

            return aim.normalized;
        }

        private float GetMaxTravel(Vector3 origin, Vector3 back, float handOffset, float scale)
        {
            if (rig == null || rig.transform == null)
            {
                return float.MaxValue;
            }

            Vector3 fromBody = origin - rig.transform.position;
            fromBody.y = 0f;
            Vector3 horizontalBack = back;
            horizontalBack.y = 0f;

            float a = Vector3.Dot(horizontalBack, horizontalBack);
            if (a < 0.0001f)
            {
                return float.MaxValue;
            }

            float margin = BodyMargin * scale;
            float halfB = Vector3.Dot(fromBody, horizontalBack);
            float c = Vector3.Dot(fromBody, fromBody) - margin * margin;
            if (c <= 0f || halfB >= 0f)
            {
                return float.MaxValue;
            }

            float discriminant = halfB * halfB - a * c;
            if (discriminant <= 0f)
            {
                return float.MaxValue;
            }

            float entry = (-halfB - Mathf.Sqrt(discriminant)) / a;
            return Mathf.Max(0f, entry - handOffset);
        }

        private void PlaceAnchor(float progress)
        {
            if (slingshot == null || pullAnchor == null || slingshot.centerOrigin == null)
            {
                return;
            }

            float scale = GetSlingshotScale();
            float handOffset = GetHandOffset(slingshot);
            float maxDraw = Mathf.Max(slingshot.maxDraw, 0f);
            float pullDistance = (MinPullOffset + Mathf.Clamp01(progress) * maxDraw) * scale;
            Vector3 origin = slingshot.centerOrigin.position;
            Vector3 back = -GetAimDirection();
            float maxTravel = GetMaxTravel(origin, back, handOffset, scale);
            float travel = Mathf.Min(pullDistance, maxTravel);

            Vector3 position = origin + back * (handOffset + travel);
            pullAnchor.transform.SetPositionAndRotation(position, anchorRotation);
        }

        private float GetProjectileRadius(Slingshot target)
        {
            if (target == null)
            {
                return projectileRadius;
            }

            if (radiusResolved && radiusSource == target)
            {
                return projectileRadius;
            }

            radiusSource = target;
            radiusResolved = true;

            try
            {
                if (dummyRadiusField != null)
                {
                    object value = dummyRadiusField.GetValue(target);
                    if (value is float && (float)value > 0f)
                    {
                        projectileRadius = (float)value;
                        return projectileRadius;
                    }
                }

                if (projectilePrefabField != null)
                {
                    GameObject prefab = projectilePrefabField.GetValue(target) as GameObject;
                    if (prefab != null)
                    {
                        SphereCollider sphere = prefab.GetComponent<SphereCollider>();
                        if (sphere != null && sphere.radius > 0f)
                        {
                            projectileRadius = sphere.radius;
                            return projectileRadius;
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            return projectileRadius;
        }

        private void ReleaseControlledSlingshot()
        {
            Slingshot old = slingshot;
            FinishDraw(false);
            controlling = false;
            slingshot = null;

            if (old == null)
            {
                return;
            }

            try
            {
                EquipmentInteractor interactor = EquipmentInteractor.instance;
                if (interactor != null)
                {
                    interactor.ForceDropEquipment(old);
                }

                old.itemState = TransferrableObject.ItemStates.State0;
                old.latched = false;
                old.canAutoGrabLeft = true;
                old.canAutoGrabRight = true;

                TransferrableObject.PositionState state = old.currentState;
                if (state == TransferrableObject.PositionState.InLeftHand || state == TransferrableObject.PositionState.InRightHand)
                {
                    old.currentState = TransferrableObject.PositionState.OnChest;
                }
            }
            catch (Exception)
            {
            }
        }

        private void Deactivate()
        {
            ReleaseControlledSlingshot();
            offHandMap = null;
            rig = null;
            triggerLatched = false;
            activeSide = -1;
        }

        private void TryEnsureSlingshot()
        {
            if (activeSide == -1 || rig == null)
            {
                return;
            }

            if (Time.time < activeSince + EquipDelay)
            {
                return;
            }

            if (Time.time < lastEquipAttempt + EquipRetryDelay)
            {
                return;
            }

            if (!CosmeticsController.hasInstance || CosmeticsController.instance == null)
            {
                return;
            }

            CosmeticsController controller = CosmeticsController.instance;
            if (controller.currentWornSet == null)
            {
                return;
            }

            if (controller.currentWornSet.HasItem("Slingshot"))
            {
                if (Time.time < activeSince + AlreadyWornWaitDelay)
                {
                    return;
                }
                lastEquipAttempt = Time.time;
                controller.UpdateWornCosmetics(true);
                return;
            }

            CosmeticsController.CosmeticItem item = controller.GetItemFromDict("Slingshot");
            if (item.isNullItem)
            {
                return;
            }

            lastEquipAttempt = Time.time;
            controller.ApplyCosmeticItemToSet(controller.currentWornSet, item, true, false);
            controller.UpdateWornCosmetics(true);
            Logger.LogInfo("OneHandedBrawl equipped the Paintbrawl slingshot.");
        }
    }
}
