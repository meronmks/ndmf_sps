using System;
using System.Collections.Generic;
using System.Drawing.Design;
using System.Linq;
using nadena.dev.modular_avatar.core;
using nadena.dev.ndmf;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDKBase;
using Object = UnityEngine.Object;

namespace com.meronmks.ndmfsps
{
    using runtime;
    using UnityEditor;
    using UnityEditor.Animations;
    
    internal static class Processor
    {
        private static SPSforNDMFTagComponent[] components;
        private static Socket[] sockets;
        private static Plug[] plugs;
        private static Dictionary<Socket, Transform> socketBakeRoots;

        // VRCFury 1.1349.0以降(SPS2)で旧SPSシェーダーが検出できない場合に true。
        // この場合Plugの処理をスキップする。
        private static bool skipPlugs;

        internal static readonly string[] selfContacts =
        {
            "Hand",
            "Finger",
            "Foot"
        };

        internal static readonly string[] bodyContacts =
        {
            "Head",
            "Hand",
            "Foot",
            "Finger"
        };
        
        internal enum ReceiverParty
        {
            Self,
            Others,
            Both
        }

        internal static void FindSpsComponents(BuildContext ctx)
        {
            sockets = ctx.AvatarRootObject.GetComponentsInChildren<Socket>(true);
            plugs = ctx.AvatarRootObject.GetComponentsInChildren<Plug>(true);

            // Plugの利用にはVRCFuryの旧SPSが必要。利用できない場合はPlug処理をスキップし、
            // 原因(VRCFury未インストール / SPS2)に応じたメッセージをNDMFエラーコンソールに通知する。
            var spsStatus = ShaderPatcher.GetSpsSupportStatus();
            skipPlugs = plugs.Length > 0 && spsStatus != ShaderPatcher.SpsSupportStatus.Supported;
            if (skipPlugs)
            {
                NDMFConsole.LogError(spsStatus == ShaderPatcher.SpsSupportStatus.VRCFuryNotFound
                    ? "ndmf.console.plug.vrcfuryNotFound"
                    : "ndmf.console.plug.spsShaderNotFound");
            }
        }
        
        internal static void CreateComponent(BuildContext ctx)
        {
            var animator = ctx.AvatarRootObject.GetComponent<Animator>();
            socketBakeRoots = new Dictionary<Socket, Transform>();

            foreach (var socket in sockets)
            {
                var bakedSpsSocket = CreateParentGameObject("BakedSpsSocket", socket.transform);
                socketBakeRoots[socket] = bakedSpsSocket.transform;
                bakedSpsSocket.transform.localPosition = socket.position;
                bakedSpsSocket.transform.localRotation = Quaternion.Euler(socket.rotation);

                var bakeRoot = bakedSpsSocket.transform;
                SocketProcessor.CreateSender(animator, bakeRoot, socket);
                SocketProcessor.CreateLights(bakeRoot, socket.mode);
                SocketProcessor.CreateHaptics(ctx, animator, bakeRoot, socket);
                if (socket.enableDepthAnimations)
                {
                    SocketProcessor.CreateVRCContacts(ctx, bakeRoot, socket);
                }
                SocketProcessor.CreateAutoDistance(ctx, bakeRoot, socket);
            }

            // SPS2(VRCFury 1.1349.0以降)ではPlug処理をスキップする
            if (skipPlugs) return;

            foreach (var plug in plugs)
            {
                var size = PlugProcessor.GetWorldSize(plug);
                var bakedSpsPlug = PlugProcessor.CreateBakedSpsPlug(plug);
                bakedSpsPlug.transform.localPosition = size.localPosition;
                bakedSpsPlug.transform.localRotation = size.localRotation;

                PlugProcessor.CreateSenders(bakedSpsPlug, plug, size, animator);
                PlugProcessor.CreateHaptic(bakedSpsPlug, plug, size, animator);
                PlugProcessor.CreateSpsPlus(bakedSpsPlug, plug, size, animator);

                foreach (var renderer in size.renderers)
                {
                    SkinnedMeshRenderer skin = null;
                    try
                    {
                        skin = PlugProcessor.CreateNormalizeRenderer(renderer, bakedSpsPlug, size.worldLength);
                        
                        var spsBlendshapes = plug.animatedBlendshapes
                            .Where(b => skin.sharedMesh.GetBlendShapeIndex(b) >= 0)
                            .Distinct()
                            .Take(16)
                            .ToArray();

                        var activeFromMask = PlugProcessor.GetMask(skin, plug);
                        
                        //TODO: ここでAutoRig設定？
                        
                        var spsBaked = PlugProcessor.BakeTexture2D(skin, activeFromMask, spsBlendshapes);

                        var materials = skin.sharedMaterials;
                        for (var j = 0; j < materials.Length; j++)
                        {
                            var sourceMaterial = materials[j];
                            var (newShader, _) = ShaderPatcher.Patch(sourceMaterial.shader);

                            var material = new Material(sourceMaterial.shader);
                            material.name = sourceMaterial.name;
                            material.CopyPropertiesFromMaterial(sourceMaterial);
                            material.shader = newShader;
                            material.SetFloat("_SPS_Enabled", 1f);
                            bakedSpsPlug.SetActive(true);
                            material.SetFloat("_SPS_Length", size.worldLength);
                            material.SetFloat("_SPS_BakedLength", size.worldLength);
                            material.SetFloat("_SPS_Overrun", plug.allowHoleOverrun ? 1f : 0f);
                            material.SetTexture("_SPS_Bake", spsBaked);
                            material.SetFloat("_SPS_BlendshapeCount", spsBlendshapes.Length);
                            material.SetFloat("_SPS_BlendshapeVertCount", skin.sharedMesh.vertexCount);
                            for (var i = 0; i < spsBlendshapes.Length; i++) {
                                var name = spsBlendshapes[i];
                                var id = skin.sharedMesh.GetBlendShapeIndex(name);
                                if (id >= 0) {
                                    material.SetFloat("_SPS_Blendshape" + i, skin.GetBlendShapeWeight(id));
                                }
                            }
                            ObjectRegistry.RegisterReplacedObject(sourceMaterial, material);
                            materials[j] = material;
                        }
                        skin.sharedMaterials = materials;
                    }
                    catch (Exception e)
                    {
                        NDMFConsole.LogError("ndmf.console.plug.failedToConfigureRenderer", e);
                    }
                    
                    if (skin == null) continue;
                    var scaledProps = PlugProcessor.GetScaleProps(skin.sharedMaterials);
                    if (scaledProps.Count == 0)
                    {
                        continue;
                    }
                    
                    skin.sharedMaterials = skin.sharedMaterials.Select(mat => {
                        var isTps = IsTps(mat);
                        var isSps = IsSps(mat);

                        if (!isTps && !isSps) return mat;

                        mat = Object.Instantiate(mat);
                        if (isTps) {
                            if (IsLocked(mat))
                            {
                                throw new Exception();
                            }
                            mat.SetOverrideTag("_TPS_PenetratorLengthAnimated", "1");
                            mat.SetOverrideTag("_TPS_PenetratorScaleAnimated", "1");
                        }
                        if (isSps) {
                            mat.SetOverrideTag("_SPS_LengthAnimated", "1");
                        }
                        return mat;
                    }).ToArray();
                    
                    var props = scaledProps.Select(p => (skin.gameObject, skin.GetType(), $"material.{p.Key}", p.Value));

                    PlugProcessor.CreateScaleDetector(ctx, bakedSpsPlug, plug, props);
                }
                
            }
        }

        internal static void CreateAnim(BuildContext ctx)
        {
            foreach (var socket in sockets)
            {
                int i = 0;
                foreach (var depthAction in socket.depthActions)
                {
                    SocketProcessor.CreateDepthAnims(ctx, socket, depthAction, i);
                    i++;
                }

                SocketProcessor.CreateActiveAnimations(ctx, socket, socket.activeAnimationActions, socketBakeRoots[socket]);
            }

            // SPS2(VRCFury 1.1349.0以降)ではPlug処理をスキップする
            if (skipPlugs) return;

            foreach (var plug in plugs)
            {
                int i = 0;
                foreach (var depthAction in plug.depthActions)
                {
                    PlugProcessor.CreateDepthAnims(ctx, plug, depthAction, i);
                    i++;
                }
                PlugProcessor.CreatePostBakeActions(ctx, plug, plug.postBakeActions);
            }
        }

        /**
         * 本家がSocketのみ有効無効のメニュー自動生成っぽいのでそれに合わせる
         */
        internal static void CreateMenu(BuildContext ctx)
        {
            if (sockets.Length == 0) return;
            var menuTarget = ctx.AvatarRootObject.GetComponentInChildren<SPSMenuTarget>(true);
            GameObject spsMenusObjectRoot;

            if (menuTarget == null)
            {
                spsMenusObjectRoot = new GameObject("SPS_Soket_Menu");
                spsMenusObjectRoot.transform.parent = ctx.AvatarRootTransform;
                spsMenusObjectRoot.AddComponent<ModularAvatarMenuInstaller>();
            }
            else
            {
                spsMenusObjectRoot = menuTarget.gameObject;
            }
            
            var maRootManuItem = spsMenusObjectRoot.AddComponent<ModularAvatarMenuItem>();

            maRootManuItem.Control = new VRCExpressionsMenu.Control();
            maRootManuItem.Control.type = VRCExpressionsMenu.Control.ControlType.SubMenu;
            maRootManuItem.MenuSource = SubmenuSource.Children;
            spsMenusObjectRoot.AddComponent<ModularAvatarMenuGroup>();
            
            foreach (var socket in sockets)
            {
                var objectName = socket.gameObject.name.Replace("/", "_");
                var socketMenuObject = new GameObject(objectName);
                socketMenuObject.transform.parent = spsMenusObjectRoot.transform;
                var maManuItem = socketMenuObject.AddComponent<ModularAvatarMenuItem>();
                maManuItem.Control = new VRCExpressionsMenu.Control();
                maManuItem.Control.type = VRCExpressionsMenu.Control.ControlType.Toggle;
                maManuItem.Control.value = 1f;
                maManuItem.Control.parameter = new VRCExpressionsMenu.Control.Parameter();
                maManuItem.Control.parameter.name = $"{objectName}/Socket/Active";
                var maParameters = socketMenuObject.AddComponent<ModularAvatarParameters>();
                var parms = new List<ParameterConfig>();
                var parm = new ParameterConfig();
                parm.defaultValue = 1f;
                parm.nameOrPrefix = $"{objectName}/Socket/Active";
                parm.syncType = ParameterSyncType.Bool;
                parms.Add(parm);
                maParameters.parameters = parms;
            }
        }

        internal static void RemoveComponent(BuildContext ctx)
        {
            foreach (var component in ctx.AvatarRootObject.GetComponentsInChildren<SPSforNDMFTagComponent>(true))
            {
                Object.DestroyImmediate(component);
            }
        }

        internal static void Validation(BuildContext ctx)
        {
            var components = ctx.AvatarRootObject.GetComponentsInChildren<ContactBase>(true);
            if (components.Length > 256)
            {
                NDMFConsole.LogWarning("ndmf.console.contact.maximumlimit",components.Length);
            }
        }

        internal static GameObject CreateParentGameObject(string name, Transform root)
        {
            var parent = new GameObject(name);
            parent.transform.SetParent(root);
            ResetTransform(parent.transform);
            return parent;
        }

        internal static void ResetTransform(Transform transform)
        {
            transform.localPosition = Vector3.zero;
            transform.localRotation = Quaternion.identity;
            transform.localScale = Vector3.one;
        }

        internal static void CreateVRCContactReceiver(
            GameObject target,
            float radius, 
            Vector3 pos,
            string[] collisionTags, 
            string parameter,
            Animator animator,
            ReceiverParty party,
            bool localOnly = false, 
            float height = 0,
            Quaternion rot = default,
            ContactReceiver.ReceiverType receiverType = ContactReceiver.ReceiverType.Proximity,
            bool worldScale = true,
            bool useHipAvoidance = true)
        {
            if (party == ReceiverParty.Both)
            {
                var otherTarget = CreateParentGameObject("Others", target.transform);
                CreateVRCContactReceiver(otherTarget, radius, pos, collisionTags, $"{parameter}/Others", animator, ReceiverParty.Others, localOnly, height, rot, receiverType, worldScale, useHipAvoidance);
                var selfTarget = CreateParentGameObject("Self", target.transform);
                CreateVRCContactReceiver(selfTarget, radius, pos, collisionTags, $"{parameter}/Self", animator, ReceiverParty.Self, localOnly, height, rot, receiverType, worldScale, useHipAvoidance);
                return;
            }
            
            var receiver = target.AddComponent<VRCContactReceiver>();
            receiver.shapeType = ContactBase.ShapeType.Sphere;
            receiver.radius = radius;
            receiver.position = pos;
            receiver.allowSelf = party == ReceiverParty.Self;
            receiver.allowOthers = party == ReceiverParty.Others;
            receiver.localOnly = localOnly;
            receiver.receiverType = receiverType;
            receiver.parameter = parameter;
            
            var maMergeAnimator = target.AddComponent<ModularAvatarMergeAnimator>();
            var controller = new AnimatorController();
            controller.AddParameter(parameter, AnimatorControllerParameterType.Float);
            maMergeAnimator.animator = controller;
            maMergeAnimator.layerType = VRCAvatarDescriptor.AnimLayerType.FX;
            maMergeAnimator.matchAvatarWriteDefaults = true;
            
            if (height > 0) {
                receiver.shapeType = ContactBase.ShapeType.Capsule;
                receiver.height = height;
                receiver.rotation = rot;
            }

            if (worldScale)
            {
                receiver.position /= target.transform.lossyScale.x;
                receiver.radius /= target.transform.lossyScale.x;
                receiver.height /= target.transform.lossyScale.x;
            }
            
            AddTags(receiver, "", collisionTags);
            
            if (animator == null || !animator.isHuman) return;
            var bone = animator.GetBoneTransform(HumanBodyBones.Hips);
            if (bone == null) return;
            if (party == ReceiverParty.Self && target == bone.gameObject && useHipAvoidance)
            {
                AddTags(receiver, "_SelfNotOnHips", collisionTags);
            }
        }

        internal static void CreateVRCContactSender(
            GameObject target,
            float radius, 
            Vector3 pos, 
            Quaternion rot, 
            string[] collisionTags,
            Animator animator,
            bool worldScale = true,
            bool useHipAvoidance = true,
            float height = 0)
        {
            var sender = target.AddComponent<VRCContactSender>();
            
            sender.shapeType = ContactBase.ShapeType.Sphere;
            sender.radius = radius;
            sender.position = pos;
            sender.rotation = rot;
            
            if (height > 0)
            {
                sender.shapeType = ContactBase.ShapeType.Capsule;
                sender.height = height;
                sender.rotation = rot;
            }

            if (worldScale)
            {
                sender.position /= target.transform.lossyScale.x;
                sender.radius /= target.transform.lossyScale.x;
                sender.height /= target.transform.lossyScale.x;
            }

            AddTags(sender, "", collisionTags);

            if (animator == null || !animator.isHuman) return;
            var bone = animator.GetBoneTransform(HumanBodyBones.Hips);
            if (bone == null) return;
            if (target == bone.gameObject || !useHipAvoidance)
            {
                AddTags(sender, "_SelfNotOnHips", collisionTags);
            }
        }

        private static void AddTags(VRCContactSender sender,string suffix, string[] tags)
        {
            sender.collisionTags.AddRange(CreateTags(tags, suffix));
        }

        private static void AddTags(VRCContactReceiver receiver, string suffix, string[] tags)
        {
            receiver.collisionTags.AddRange(CreateTags(tags, suffix));
        }

        private static List<string> CreateTags(string[] tags, params string[] suffix)
        {
            return tags.SelectMany(tag =>
            {
                if (!tag.StartsWith("SPSLL_") && !tag.StartsWith("SPS_") && !tag.StartsWith("TPS_"))
                {
                    return new[] { tag };
                }

                return suffix.Select(s => tag + s);
            }).ToList();
        }

        internal static Transform GetMeshRoot(Renderer r)
        {
            if (r is SkinnedMeshRenderer skin && skin.rootBone != null)
            {
                return skin.rootBone;
            }

            return r.transform;
        }

        internal static Quaternion? GetMaterialDpsRotation(Renderer r)
        {
            return r.sharedMaterials.Select(GetMaterialDpsRotation).FirstOrDefault(c => c != null);
        }

        internal static Quaternion? GetMaterialDpsRotation(Material mat)
        {
            if (IsDps(mat))
            {
                return Quaternion.identity;
            }

            if (IsTps(mat))
            {
                return GetTpsRotation(mat);
            }

            return null;
        }

        internal static bool IsDps(Material mat)
        {
            if (mat == null) return false;
            if (!mat.shader) return false;
            if (mat.shader.name == "Raliv/Penetrator") return true;
            if (mat.shader.name.Contains("XSToon") && mat.shader.name.Contains("Penetrator")) return true;
            if (mat.HasProperty("_PenetratorEnabled") && mat.GetFloat("_PenetratorEnabled") > 0) return true;
            if (mat.shader.name.Contains("DPS") && mat.HasProperty("_ReCurvature")) return true;
            return false;
        }

        internal static bool IsTps(Material mat)
        {
            if (mat == null) return false;
            return mat.HasProperty("_TPSPenetratorEnabled") && mat.GetFloat("_TPSPenetratorEnabled") > 0;
        }

        internal static bool IsSps(Material mat)
        {
            if (mat == null) return false;
            return mat.HasProperty("_SPS_Bake");
        }

        internal static bool IsLocked(Material mat)
        {
            if (mat == null) return false;
            if (mat.shader == null) return false;
            return mat.shader.name.ToLower().Contains("locked");
        }

        internal static Quaternion GetTpsRotation(Material mat)
        {
            if (mat.HasProperty("_TPS_PenetratorForward")) {
                var c = mat.GetVector("_TPS_PenetratorForward");
                return Quaternion.LookRotation(new Vector3(c.x, c.y, c.z));
            }
            return Quaternion.identity;
        }

        /// <summary>
        /// VRCFury の CreateNearestMatchPathRewriter 相当。
        /// animObject から rootObject に向かって親を遡りながら、
        /// originalPath と結合して実在するオブジェクトへのパスを探す。
        /// </summary>
        internal static string ResolveNearestMatchPath(string originalPath, GameObject animObject, GameObject rootObject)
        {
            var current = animObject.transform;
            var rootTransform = rootObject.transform;
            while (current != null)
            {
                var prefix = AnimationUtility.CalculateTransformPath(current, rootTransform);
                var testPath = string.IsNullOrEmpty(prefix)
                    ? originalPath
                    : string.IsNullOrEmpty(originalPath)
                        ? prefix
                        : $"{prefix}/{originalPath}";
                if (rootTransform.Find(testPath) != null)
                {
                    return testPath;
                }
                if (current == rootTransform) break;
                current = current.parent;
            }
            return originalPath;
        }

        /// <summary>
        /// AnimationClip 内の全バインディングのパスを nearest-match で書き換える。
        /// </summary>
        internal static void RewriteClipPaths(AnimationClip clip, GameObject animObject, GameObject rootObject)
        {
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                var newPath = ResolveNearestMatchPath(binding.path, animObject, rootObject);
                if (newPath != binding.path)
                {
                    AnimationUtility.SetEditorCurve(clip, binding, null);
                    var newBinding = binding;
                    newBinding.path = newPath;
                    AnimationUtility.SetEditorCurve(clip, newBinding, curve);
                }
            }
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                var newPath = ResolveNearestMatchPath(binding.path, animObject, rootObject);
                if (newPath != binding.path)
                {
                    AnimationUtility.SetObjectReferenceCurve(clip, binding, null);
                    var newBinding = binding;
                    newBinding.path = newPath;
                    AnimationUtility.SetObjectReferenceCurve(clip, newBinding, keys);
                }
            }
        }

        internal static (AnimationClip, AnimationClip) CreateAnimationClip(BuildContext ctx, GameObject clipRoot, List<IAction> actions, AnimatorState animatorState)
        {
            var onClip = new AnimationClip();
            var offClip = new AnimationClip();

            onClip.name = "on";
            offClip.name = "off";

            var firstClip = actions
                .OfType<AnimationClipAction>()
                .Select(action => action.clip)
                .FirstOrDefault();

            if (firstClip)
            {
                var copy = Object.Instantiate(firstClip);
                copy.name = onClip.name;
                RewriteClipPaths(copy, clipRoot, ctx.AvatarRootObject);
                onClip = copy;
            }
            
            foreach (var action in actions)
            {
                switch (action)
                {
                    case AnimationClipAction clipAction:
                    {
                        if (clipAction.clip == null || clipAction.clip == firstClip) break;
                        var copy = Object.Instantiate(clipAction.clip);
                        RewriteClipPaths(copy, clipRoot, ctx.AvatarRootObject);
                        onClip = copy;
                        break;
                    }
                    case ObjectToggleAction objectToggleAction:
                    {
                        if (objectToggleAction.obj == null) break;
                        var onState = true;
                        if (objectToggleAction.mode == ObjectToggleAction.Mode.TurnOff)
                        {
                            onState = false;
                        }
                        else if (objectToggleAction.mode == ObjectToggleAction.Mode.Toggle)
                        {
                            onState = !objectToggleAction.obj.activeSelf;
                        }
                        
                        var curveBinding = new EditorCurveBinding();
                        
                        curveBinding.path = AnimationUtility.CalculateTransformPath(objectToggleAction.obj.transform, ctx.AvatarRootObject.transform);
                        curveBinding.type = typeof(GameObject);
                        curveBinding.propertyName = "m_IsActive";

                        var onCurve = new AnimationCurve();
                        onCurve.AddKey(0f, onState ? 1 : 0);

                        AnimationUtility.SetEditorCurve(onClip, curveBinding, onCurve);
                    
                        var offCurve = new AnimationCurve();
                        offCurve.AddKey(0f, !onState ? 1 : 0);

                        AnimationUtility.SetEditorCurve(offClip, curveBinding, offCurve);
                        
                        break;
                    }
                    case BlendShapeAction blendShape:
                    {
                        if (string.IsNullOrEmpty(blendShape.blendShape)) break;
                        foreach (var skin in ctx.AvatarRootObject.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                        {
                            if (!blendShape.allRenderers && blendShape.renderer != skin) continue;
                            if (!(skin.sharedMesh.GetBlendShapeIndex(blendShape.blendShape) >= 0)) continue;
                            
                            var curveBinding = new EditorCurveBinding();

                            curveBinding.path = AnimationUtility.CalculateTransformPath(skin.transform, ctx.AvatarRootObject.transform);
                            curveBinding.type = typeof(SkinnedMeshRenderer);
                            curveBinding.propertyName = $"blendShape.{blendShape.blendShape}";

                            var onCurve = new AnimationCurve();
                            onCurve.AddKey(0f, blendShape.blendShapeValue);

                            AnimationUtility.SetEditorCurve(onClip, curveBinding, onCurve);
                        }
                        break;
                    }
                    case FxFloatAction fxFloatAction:
                    {
                        if (string.IsNullOrWhiteSpace(fxFloatAction.name)) break;
                        var parameterDriver = animatorState.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
                        parameterDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter()
                        {
                            name = fxFloatAction.name,
                            value = fxFloatAction.value
                        });
                        break;
                    }
                }
            }
            return (onClip, offClip);
        }
    }
}
