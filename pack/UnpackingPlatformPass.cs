// Radical repair passes for Unpacking: stubs store/dialog/Wwise/native Windows P/Invokes.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

public static class UnpackingGamePass
{
    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var changed = new HashSet<MethodDefinition>();
        int n = 0;

        // Stub SteamManager and SteamStatsAndAchievements so Steam is never initialized or relaunched.
        n += PlatformStubs.StubType(module, "SteamManager", "UNPK", changed, log, errors);
        n += PlatformStubs.StubType(module, "SteamStatsAndAchievements", "UNPK", changed, log, errors);

        // Stub Windows file dialog wrapper (sole user32.dll / Ookii.Dialogs / System.Windows.Forms user).
        n += UnpackingPassHelpers.StubPInvokes(module, new[] { "user32" }, "UNPK", log);
        n += PlatformStubs.StubType(module, "SFB.StandaloneFileBrowserWindows", "UNPK", changed, log, errors);
        TypeDefinition winWrap = module.GetType("SFB.WindowWrapper");
        if (winWrap != null)
        {
            winWrap.Interfaces.Clear();
            log.Add("UNPK cleared interfaces on SFB.WindowWrapper");
        }

        // Stub Rewired Windows native platform initializer so Rewired uses Unity Input directly.
        n += PlatformStubs.StubMethod(module, "System.Object Rewired.Utils.ExternalTools::GetPlatformInitializer()", "UNPK", changed, log, errors);

        // Return true from SoundbankLoadScript::get_loaded() while Wwise is stubbed so boot advances to title.
        TypeDefinition sbLoad = module.GetType("SoundbankLoadScript");
        if (sbLoad != null)
        {
            MethodDefinition getLoaded = sbLoad.Methods.FirstOrDefault(m => m.Name == "get_loaded");
            if (getLoaded != null && getLoaded.HasBody)
            {
                getLoaded.Body = new MethodBody(getLoaded);
                ILProcessor il = getLoaded.Body.GetILProcessor();
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);
                changed.Add(getLoaded);
                log.Add("UNPK forced SoundbankLoadScript::get_loaded() -> true");
                n++;
            }
        }

        // Pre-fill new album name so automated tests and cancel flows stay playable without a physical keyboard.
        TypeDefinition albumType = module.GetType("albumScript");
        if (albumType != null)
        {
            MethodDefinition newAlbum = albumType.Methods.FirstOrDefault(m => m.Name == "NewAlbum" && m.HasBody);
            if (newAlbum != null)
            {
                var instrs = newAlbum.Body.Instructions;
                for (int i = 0; i + 1 < instrs.Count; i++)
                {
                    if (instrs[i].OpCode == OpCodes.Ldstr && (string)instrs[i].Operand == "" &&
                        instrs[i + 1].OpCode == OpCodes.Stfld && instrs[i + 1].Operand.ToString().Contains("albumScript::m_name"))
                    {
                        instrs[i].Operand = "Album";
                        changed.Add(newAlbum);
                        log.Add("UNPK set default new album name to \"Album\"");
                        n++;
                        break;
                    }
                }
            }
        }

        // Switch uiPlatformAdjustScript from platform.pc (2) to platform.ps4 (16) so PC-only settings
        // (Video/Resolution, Mouse Cursor, Save Folder Path, etc.) are hidden and navigation stays intact.
        TypeDefinition platAdj = module.GetType("uiPlatformAdjustScript");
        if (platAdj != null)
        {
            MethodDefinition start = platAdj.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
            if (start != null)
            {
                int replaced = 0;
                var instrs = start.Body.Instructions;
                for (int i = 0; i < instrs.Count && i < 16; i++)
                {
                    if (instrs[i].OpCode == OpCodes.Ldc_I4_2)
                    {
                        instrs[i].OpCode = OpCodes.Ldc_I4_S;
                        instrs[i].Operand = (sbyte)16;
                        replaced++;
                    }
                }
                if (replaced == 2)
                {
                    changed.Add(start);
                    log.Add("UNPK switched uiPlatformAdjustScript::Start() from platform.pc to platform.ps4");
                    n++;
                }
            }
        }

        // Default Accessibility Icon Size (accessSetting == 1) to 2x (value 1) on PS Vita's 5-inch screen,
        // while keeping Default (1x), 2x, and 3x selectable and persisted in PlayerPrefs.
        TypeDefinition gsState = module.GetType("gameStateScript");
        if (gsState != null)
        {
            MethodDefinition getAcc = gsState.Methods.FirstOrDefault(m => m.Name == "GetAccessSetting" && m.HasBody);
            if (getAcc != null)
            {
                var instrs = getAcc.Body.Instructions;
                ILProcessor il = getAcc.Body.GetILProcessor();
                for (int i = 0; i + 1 < instrs.Count; i++)
                {
                    var mr = instrs[i + 1].Operand as MethodReference;
                    if (instrs[i].OpCode == OpCodes.Ldc_I4_0 &&
                        instrs[i + 1].OpCode == OpCodes.Call && mr != null && mr.Name == "GetInt")
                    {
                        // Replace default 0 with (_setting == 1 ? 1 : 0).
                        Instruction callGetInt = instrs[i + 1];
                        il.Remove(instrs[i]);
                        il.InsertBefore(callGetInt, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(callGetInt, il.Create(OpCodes.Ldc_I4_1));
                        il.InsertBefore(callGetInt, il.Create(OpCodes.Ceq));
                        changed.Add(getAcc);
                        log.Add("UNPK defaulted gameStateScript::GetAccessSetting(iconSize) to 2x");
                        n++;
                        break;
                    }
                }
            }

            MethodDefinition setAcc = gsState.Methods.FirstOrDefault(m => m.Name == "SetAccessSetting" && m.HasBody);
            if (setAcc != null)
            {
                var instrs = setAcc.Body.Instructions;
                ILProcessor il = setAcc.Body.GetILProcessor();
                for (int i = 0; i + 1 < instrs.Count; i++)
                {
                    if (instrs[i].OpCode == OpCodes.Ldarg_1 &&
                        (instrs[i + 1].OpCode == OpCodes.Brtrue_S || instrs[i + 1].OpCode == OpCodes.Brtrue))
                    {
                        // Delete key only when _value equals the setting's default (_setting == 1 ? 1 : 0).
                        Instruction branchTarget = (Instruction)instrs[i + 1].Operand;
                        il.Remove(instrs[i + 1]);
                        il.InsertAfter(instrs[i], il.Create(OpCodes.Bne_Un_S, branchTarget));
                        il.InsertAfter(instrs[i], il.Create(OpCodes.Ceq));
                        il.InsertAfter(instrs[i], il.Create(OpCodes.Ldc_I4_1));
                        il.InsertAfter(instrs[i], il.Create(OpCodes.Ldarg_0));
                        changed.Add(setAcc);
                        log.Add("UNPK updated gameStateScript::SetAccessSetting to persist non-default iconSize=1x");
                        n++;
                        break;
                    }
                }
            }
        }
        TypeDefinition uiStrSel = module.GetType("uiStringSelect");
        if (uiStrSel != null)
        {
            MethodDefinition resetM = uiStrSel.Methods.FirstOrDefault(m => m.Name == "Reset" && m.HasBody);
            if (resetM != null)
            {
                var instrs = resetM.Body.Instructions;
                for (int i = 1; i + 3 < instrs.Count; i++)
                {
                    var mr = instrs[i].Operand as MethodReference;
                    var fr = instrs[i + 3].Operand as FieldReference;
                    if (instrs[i - 1].OpCode == OpCodes.Ldc_I4_1 &&
                        instrs[i].OpCode == OpCodes.Call && mr != null && mr.Name == "ResetAccessSetting" &&
                        instrs[i + 1].OpCode == OpCodes.Ldarg_0 &&
                        instrs[i + 2].OpCode == OpCodes.Ldc_I4_0 &&
                        instrs[i + 3].OpCode == OpCodes.Stfld && fr != null && fr.Name == "m_selection")
                    {
                        instrs[i + 2].OpCode = OpCodes.Ldc_I4_1;
                        changed.Add(resetM);
                        log.Add("UNPK updated uiStringSelect::Reset() for iconSize to default to 2x");
                        n++;
                        break;
                    }
                }
            }
        }

        // Wire PS Vita system keyboard (SceImeDialog), vibration toggle hiding, and D-Pad zoom fallback via UnpackingCompat.
        AssemblyDefinition compat = null;
        try { compat = module.AssemblyResolver.Resolve(AssemblyNameReference.Parse("UnpackingCompat")); } catch { }
        if (compat != null)
        {
            // 1. Hide gamepad vibration toggle (PS Vita has no rumble motors) and stitch UI navigation.
            TypeDefinition vibType = module.GetType("uiGamepadVibrationToggle");
            TypeDefinition uiHelper = compat.MainModule.GetType("UnpackingVita.UiHelper");
            if (vibType != null && uiHelper != null)
            {
                MethodDefinition vibStart = vibType.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
                MethodDefinition hideMethod = uiHelper.Methods.FirstOrDefault(m => m.Name == "HideAndRewire");
                if (vibStart != null && hideMethod != null)
                {
                    ILProcessor il = vibStart.Body.GetILProcessor();
                    Instruction ret = vibStart.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                    il.InsertBefore(ret, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(ret, il.Create(OpCodes.Call, module.ImportReference(hideMethod)));
                    changed.Add(vibStart);
                    log.Add("UNPK hid uiGamepadVibrationToggle and rewired selectable navigation");
                    n++;
                }
            }

            // 2. Hook albumScript::OnStartSettingName + Update to drive PS Vita SceImeDialog.
            TypeDefinition kbType = compat.MainModule.GetType("UnpackingVita.Keyboard");
            if (albumType != null && kbType != null)
            {
                MethodDefinition openSteam = kbType.Methods.FirstOrDefault(m => m.Name == "OpenFromSteam");
                MethodDefinition pollKb = kbType.Methods.FirstOrDefault(m => m.Name == "Poll");
                MethodDefinition onStartName = albumType.Methods.FirstOrDefault(m => m.Name == "OnStartSettingName" && m.HasBody);
                MethodDefinition albUpdate = albumType.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
                MethodDefinition albSetName = albumType.Methods.FirstOrDefault(m => m.Name == "SetName");
                FieldDefinition coverNameField = albumType.Fields.FirstOrDefault(f => f.Name == "m_albumCoverName");

                if (onStartName != null && openSteam != null)
                {
                    foreach (Instruction ins in onStartName.Body.Instructions)
                    {
                        var mr = ins.Operand as MethodReference;
                        if (mr != null && mr.Name == "ShowGamepadTextInput")
                        {
                            ins.Operand = module.ImportReference(openSteam);
                            changed.Add(onStartName);
                            log.Add("UNPK routed albumScript::OnStartSettingName to PS Vita SceImeDialog");
                            n++;
                            break;
                        }
                    }
                }

                if (albUpdate != null && pollKb != null && albSetName != null && coverNameField != null)
                {
                    TypeDefinition tmpInput = coverNameField.FieldType.Resolve();
                    MethodDefinition setText = tmpInput != null ? tmpInput.Methods.FirstOrDefault(m => m.Name == "set_text") : null;
                    if (setText != null)
                    {
                        var vText = new VariableDefinition(module.TypeSystem.String);
                        albUpdate.Body.Variables.Add(vText);
                        albUpdate.Body.InitLocals = true;
                        ILProcessor il = albUpdate.Body.GetILProcessor();
                        Instruction origFirst = albUpdate.Body.Instructions[0];
                        Instruction checkCancel = il.Create(OpCodes.Ldc_I4_M1);

                        il.InsertBefore(origFirst, il.Create(OpCodes.Ldloca, vText));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Call, module.ImportReference(pollKb)));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Dup));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Ldc_I4_1));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Bne_Un, checkCancel));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Pop));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Ldfld, coverNameField));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vText));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Callvirt, module.ImportReference(setText)));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Call, albSetName));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Br, origFirst));
                        il.InsertBefore(origFirst, checkCancel);
                        il.InsertBefore(origFirst, il.Create(OpCodes.Bne_Un, origFirst));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(origFirst, il.Create(OpCodes.Call, albSetName));
                        changed.Add(albUpdate);
                        log.Add("UNPK added PS Vita SceImeDialog polling to albumScript::Update");
                        n++;
                    }
                }
            }

            // 3. Optimize gameplay auto-save: skip 270ms ZoneScreenshot() when endMode == 0 (unfinished)
            // and fix Witch Beam's ReadPixels Rect width/height bug (512+w/2, 256+h/2 -> w, h) for completed photos.
            TypeDefinition gameScript = module.GetType("gameScript");
            TypeDefinition gameUI = module.GetType("gameUIScript");
            TypeDefinition saveDataType = module.GetType("saveData");
            if (gameScript != null)
            {
                MethodDefinition fileSave = gameScript.Methods.FirstOrDefault(m => m.Name == "FileSave" && m.HasBody);
                if (fileSave != null)
                {
                    var instrs = fileSave.Body.Instructions;
                    ILProcessor il = fileSave.Body.GetILProcessor();
                    for (int i = 1; i < instrs.Count; i++)
                    {
                        var mr = instrs[i].Operand as MethodReference;
                        if (instrs[i].OpCode == OpCodes.Call && mr != null && mr.Name == "ZoneScreenshot" &&
                            instrs[i - 1].OpCode == OpCodes.Ldarg_0)
                        {
                            Instruction ldThis = instrs[i - 1];
                            Instruction nextIns = instrs[i + 1];
                            il.InsertBefore(ldThis, il.Create(OpCodes.Ldarg_1));
                            il.InsertBefore(ldThis, il.Create(OpCodes.Brtrue, ldThis));
                            il.InsertBefore(ldThis, il.Create(OpCodes.Ldc_I4_0));
                            il.InsertBefore(ldThis, il.Create(OpCodes.Newarr, module.TypeSystem.Byte));
                            il.InsertBefore(ldThis, il.Create(OpCodes.Br, nextIns));
                            changed.Add(fileSave);
                            log.Add("UNPK skipped ZoneScreenshot() on mid-level auto-saves (endMode == 0)");
                            n++;
                            break;
                        }
                    }
                }

                MethodDefinition zoneShot = gameScript.Methods.FirstOrDefault(m => m.Name == "ZoneScreenshot" && m.HasBody);
                if (zoneShot != null)
                {
                    var instrs = zoneShot.Body.Instructions;
                    ILProcessor il = zoneShot.Body.GetILProcessor();
                    for (int i = 12; i < instrs.Count; i++)
                    {
                        var mr = instrs[i].Operand as MethodReference;
                        if (instrs[i].OpCode == OpCodes.Newobj && mr != null &&
                            mr.DeclaringType.FullName == "UnityEngine.Rect" &&
                            instrs[i - 12].OpCode == OpCodes.Ldc_I4 && (int)instrs[i - 12].Operand == 512 &&
                            instrs[i - 11].OpCode == OpCodes.Ldloc_0 &&
                            instrs[i - 8].OpCode == OpCodes.Add &&
                            instrs[i - 7].OpCode == OpCodes.Conv_R4 &&
                            instrs[i - 6].OpCode == OpCodes.Ldc_I4 && (int)instrs[i - 6].Operand == 256 &&
                            instrs[i - 5].OpCode == OpCodes.Ldloc_1 &&
                            instrs[i - 2].OpCode == OpCodes.Add &&
                            instrs[i - 1].OpCode == OpCodes.Conv_R4)
                        {
                            // Replace (512 + w/2) with w (ldloc.0) and (256 + h/2) with h (ldloc.1).
                            Instruction convW = instrs[i - 7];
                            Instruction convH = instrs[i - 1];
                            var toRemove = new List<Instruction>
                            {
                                instrs[i - 12], instrs[i - 11], instrs[i - 10], instrs[i - 9], instrs[i - 8],
                                instrs[i - 6], instrs[i - 5], instrs[i - 4], instrs[i - 3], instrs[i - 2]
                            };
                            il.InsertBefore(convW, il.Create(OpCodes.Ldloc_0));
                            il.InsertBefore(convH, il.Create(OpCodes.Ldloc_1));
                            foreach (Instruction r in toRemove) il.Remove(r);
                            changed.Add(zoneShot);
                            log.Add("UNPK fixed gameScript::ZoneScreenshot ReadPixels Rect width/height");
                            n++;
                            break;
                        }
                    }
                }
            }

            // 4. Notify on gameScript::Zoom and add gameUIScript::LateUpdate D-Pad zoom + VitaRender Cheats bridge.
            TypeDefinition zoomHelper = compat.MainModule.GetType("UnpackingVita.GameplayZoom");
            TypeDefinition cheatHelper = compat.MainModule.GetType("UnpackingVita.Cheats");
            if (zoomHelper != null && gameScript != null && gameUI != null)
            {
                MethodDefinition notifyZoom = zoomHelper.Methods.FirstOrDefault(m => m.Name == "NotifyZoom");
                MethodDefinition pollZoom = zoomHelper.Methods.FirstOrDefault(m => m.Name == "PollFallbackZoom");
                MethodDefinition gsZoom = gameScript.Methods.FirstOrDefault(m => m.Name == "Zoom" && m.HasBody);
                if (notifyZoom != null && gsZoom != null)
                {
                    ILProcessor il = gsZoom.Body.GetILProcessor();
                    il.InsertBefore(gsZoom.Body.Instructions[0], il.Create(OpCodes.Call, module.ImportReference(notifyZoom)));
                    changed.Add(gsZoom);
                    log.Add("UNPK hooked gameScript::Zoom for D-Pad zoom deduplication");
                    n++;
                }

                FieldDefinition fGame = gameUI.Fields.FirstOrDefault(f => f.Name == "m_game");
                FieldDefinition fScreen = gameUI.Fields.FirstOrDefault(f => f.Name == "m_screen");
                FieldDefinition fSwitch = gameUI.Fields.FirstOrDefault(f => f.Name == "m_screenSwitch");
                FieldDefinition fZoomLvl = gameScript.Fields.FirstOrDefault(f => f.Name == "m_zoomLevel");
                FieldDefinition fZoomMin = gameScript.Fields.FirstOrDefault(f => f.Name == "m_zoomLevelMin");
                FieldDefinition fZoomMax = gameScript.Fields.FirstOrDefault(f => f.Name == "m_zoomLevelMax");
                FieldDefinition fPlayback = gameScript.Fields.FirstOrDefault(f => f.Name == "m_playbackModeActive");
                FieldDefinition fEndMode = gameScript.Fields.FirstOrDefault(f => f.Name == "m_endMode");
                FieldDefinition fIfaceActive = gameScript.Fields.FirstOrDefault(f => f.Name == "m_interfaceActive");
                FieldDefinition fValidAny = gameScript.Fields.FirstOrDefault(f => f.Name == "m_itemsValidAnywhere");
                MethodDefinition gsComplete = gameScript.Methods.FirstOrDefault(m => m.Name == "Complete" && m.Parameters.Count == 0);
                MethodDefinition gsCancelStar = gameScript.Methods.FirstOrDefault(m => m.Name == "CancelStar" && m.Parameters.Count == 0);
                MethodDefinition gsEvalStar = gameScript.Methods.FirstOrDefault(m => m.Name == "EvaluateStar" && m.Parameters.Count == 0);
                MethodDefinition uiZoomIn = gameUI.Methods.FirstOrDefault(m => m.Name == "ZoomIn");
                MethodDefinition uiZoomOut = gameUI.Methods.FirstOrDefault(m => m.Name == "ZoomOut");
                MethodDefinition unlockStickers = saveDataType != null
                    ? saveDataType.Methods.FirstOrDefault(m => m.Name == "UnlockSticker" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.IsArray)
                    : null;
                MethodDefinition pollCheat = cheatHelper != null ? cheatHelper.Methods.FirstOrDefault(m => m.Name == "PollAction") : null;
                MethodDefinition syncPlace = cheatHelper != null ? cheatHelper.Methods.FirstOrDefault(m => m.Name == "SyncPlaceAnywhere") : null;
                MethodDefinition allStickers = cheatHelper != null ? cheatHelper.Methods.FirstOrDefault(m => m.Name == "AllStickerIds") : null;

                if (pollZoom != null && fGame != null && fScreen != null && fSwitch != null &&
                    fZoomLvl != null && fZoomMin != null && fZoomMax != null && fPlayback != null &&
                    uiZoomIn != null && uiZoomOut != null &&
                    gameUI.Methods.All(m => m.Name != "LateUpdate"))
                {
                    var lateUpdate = new MethodDefinition("LateUpdate",
                        MethodAttributes.Private | MethodAttributes.HideBySig, module.TypeSystem.Void);
                    var body = new MethodBody(lateUpdate) { InitLocals = true };
                    var vDir = new VariableDefinition(module.TypeSystem.Int32);
                    var vSync = new VariableDefinition(module.TypeSystem.Int32);
                    var vAct = new VariableDefinition(module.TypeSystem.Int32);
                    body.Variables.Add(vDir);
                    body.Variables.Add(vSync);
                    body.Variables.Add(vAct);
                    ILProcessor il = body.GetILProcessor();

                    Instruction lblRet = il.Create(OpCodes.Ret);
                    Instruction lblAfterCheats = il.Create(OpCodes.Nop);
                    Instruction lblCheckDown = il.Create(OpCodes.Ldloc, vDir);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fGame);
                    il.Emit(OpCodes.Brfalse, lblRet);

                    // Process VitaRender Cheats tab (Place Items Anywhere toggle + level completion + unlock stickers).
                    if (pollCheat != null && syncPlace != null && allStickers != null &&
                        fEndMode != null && fIfaceActive != null && fValidAny != null &&
                        gsComplete != null && gsCancelStar != null && gsEvalStar != null && unlockStickers != null)
                    {
                        Instruction lblAfterPlace = il.Create(OpCodes.Nop);
                        Instruction lblAct2 = il.Create(OpCodes.Ldloc, vAct);
                        Instruction lblAct3 = il.Create(OpCodes.Ldloc, vAct);

                        // Sync Place Items Anywhere toggle.
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fGame);
                        il.Emit(OpCodes.Ldfld, fValidAny);
                        il.Emit(OpCodes.Call, module.ImportReference(syncPlace));
                        il.Emit(OpCodes.Stloc, vSync);
                        il.Emit(OpCodes.Ldloc, vSync);
                        il.Emit(OpCodes.Brfalse, lblAfterPlace);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fGame);
                        il.Emit(OpCodes.Ldloc, vSync);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Cgt);
                        il.Emit(OpCodes.Stfld, fValidAny);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fGame);
                        il.Emit(OpCodes.Callvirt, gsCancelStar);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fGame);
                        il.Emit(OpCodes.Callvirt, gsEvalStar);
                        il.Append(lblAfterPlace);

                        // Poll one-shot cheat actions (1=Normal Star, 2=Dark Star, 3=Unlock All Stickers).
                        il.Emit(OpCodes.Call, module.ImportReference(pollCheat));
                        il.Emit(OpCodes.Stloc, vAct);

                        il.Emit(OpCodes.Ldloc, vAct);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Bne_Un, lblAct2);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fGame);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Stfld, fIfaceActive);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fGame);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Stfld, fEndMode);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fGame);
                        il.Emit(OpCodes.Callvirt, gsComplete);
                        il.Emit(OpCodes.Ret);

                        il.Append(lblAct2);
                        il.Emit(OpCodes.Ldc_I4_2);
                        il.Emit(OpCodes.Bne_Un, lblAct3);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fGame);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Stfld, fIfaceActive);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fGame);
                        il.Emit(OpCodes.Ldc_I4_2);
                        il.Emit(OpCodes.Stfld, fEndMode);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldfld, fGame);
                        il.Emit(OpCodes.Callvirt, gsComplete);
                        il.Emit(OpCodes.Ret);

                        il.Append(lblAct3);
                        il.Emit(OpCodes.Ldc_I4_3);
                        il.Emit(OpCodes.Bne_Un, lblAfterCheats);
                        il.Emit(OpCodes.Call, module.ImportReference(allStickers));
                        il.Emit(OpCodes.Call, unlockStickers);
                        il.Emit(OpCodes.Pop);
                    }

                    il.Append(lblAfterCheats);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fScreen);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fSwitch);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fGame);
                    il.Emit(OpCodes.Ldfld, fZoomLvl);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fGame);
                    il.Emit(OpCodes.Ldfld, fZoomMin);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fGame);
                    il.Emit(OpCodes.Ldfld, fZoomMax);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fGame);
                    il.Emit(OpCodes.Ldfld, fPlayback);
                    il.Emit(OpCodes.Call, module.ImportReference(pollZoom));
                    il.Emit(OpCodes.Stloc, vDir);

                    il.Emit(OpCodes.Ldloc, vDir);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ble, lblCheckDown);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, uiZoomIn);
                    il.Emit(OpCodes.Ret);

                    il.Append(lblCheckDown);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Bge, lblRet);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, uiZoomOut);
                    il.Append(lblRet);

                    lateUpdate.Body = body;
                    gameUI.Methods.Add(lateUpdate);
                    changed.Add(lateUpdate);
                    log.Add("UNPK added gameUIScript::LateUpdate D-Pad zoom + VitaRender Cheats bridge");
                    n++;
                }
            }

            // 5. Enable local saves in saveData by replacing SteamManager::get_Initialized() with true inside saveData.
            if (saveDataType != null)
            {
                int sdSites = 0;
                foreach (MethodDefinition m in saveDataType.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (Instruction ins in m.Body.Instructions)
                    {
                        var mr = ins.Operand as MethodReference;
                        if (ins.OpCode == OpCodes.Call && mr != null &&
                            mr.DeclaringType.Name == "SteamManager" && mr.Name == "get_Initialized")
                        {
                            ins.OpCode = OpCodes.Ldc_I4_1;
                            ins.Operand = null;
                            changed.Add(m);
                            sdSites++;
                        }
                    }
                }
                if (sdSites > 0)
                {
                    log.Add("UNPK enabled local persistence in saveData (" + sdSites + " SteamManager::get_Initialized checks)");
                    n += sdSites;
                }
            }

            // 6. Inject native PS Vita hardware buttons directly into controlScheme_gamepad::Poll()
            // so Start (Pause), L/R (Change Room/Page), Select (Photo Mode), and D-Pad always work reliably.
            TypeDefinition gpType = module.GetType("controlScheme_gamepad");
            TypeDefinition gpBridge = compat.MainModule.GetType("UnpackingVita.GamepadBridge");
            if (gpType != null && gpBridge != null)
            {
                MethodDefinition gpPoll = gpType.Methods.FirstOrDefault(m => m.Name == "Poll" && m.HasBody);
                FieldDefinition fCurBtns = gpType.Fields.FirstOrDefault(f => f.Name == "m_curGamepadButtonState");
                MethodDefinition applyVita = gpBridge.Methods.FirstOrDefault(m => m.Name == "ApplyVitaButtons");
                if (gpPoll != null && fCurBtns != null && applyVita != null)
                {
                    var instrs = gpPoll.Body.Instructions;
                    ILProcessor il = gpPoll.Body.GetILProcessor();
                    for (int i = 0; i + 1 < instrs.Count; i++)
                    {
                        var fr = instrs[i + 1].Operand as FieldReference;
                        if (instrs[i].OpCode == OpCodes.Ldarg_0 &&
                            instrs[i + 1].OpCode == OpCodes.Ldfld && fr != null && fr.Name == "m_currentActiveGamepadSlot")
                        {
                            Instruction anchor = instrs[i];
                            il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
                            il.InsertBefore(anchor, il.Create(OpCodes.Ldfld, fCurBtns));
                            il.InsertBefore(anchor, il.Create(OpCodes.Call, module.ImportReference(applyVita)));
                            changed.Add(gpPoll);
                            log.Add("UNPK hooked controlScheme_gamepad::Poll() for native PS Vita buttons (Start/L/R/D-Pad)");
                            n++;
                            break;
                        }
                    }
                }
            }

            // 6. Disable Canvas.pixelPerfect on PS Vita: Unpacking already pixel-snaps all UI positions
            // with Mathf.Round(), and pixelPerfect=true forces OnRectTransformDimensionsChange() -> full
            // layout/mesh rebuild on all 241-302 CanvasRenderers every frame during album PhotoPlace and
            // gameplay cursor/HUD movement.
            MethodDefinition disablePP = uiHelper != null ? uiHelper.Methods.FirstOrDefault(m => m.Name == "DisablePixelPerfectCanvases") : null;
            if (disablePP != null)
            {
                TypeDefinition ihType = module.GetType("inputHandler");
                if (ihType != null)
                {
                    MethodDefinition onLvl = ihType.Methods.FirstOrDefault(m => m.Name == "OnLevelWasLoaded" && m.HasBody);
                    if (onLvl != null)
                    {
                        ILProcessor il = onLvl.Body.GetILProcessor();
                        il.InsertBefore(onLvl.Body.Instructions[0], il.Create(OpCodes.Call, module.ImportReference(disablePP)));
                        changed.Add(onLvl);
                        log.Add("UNPK hooked inputHandler::OnLevelWasLoaded to disable Canvas.pixelPerfect on Vita");
                        n++;
                    }
                }
                if (albumType != null)
                {
                    MethodDefinition albOnEnable = albumType.Methods.FirstOrDefault(m => m.Name == "OnEnable" && m.HasBody);
                    if (albOnEnable != null)
                    {
                        ILProcessor il = albOnEnable.Body.GetILProcessor();
                        il.InsertBefore(albOnEnable.Body.Instructions[0], il.Create(OpCodes.Call, module.ImportReference(disablePP)));
                        changed.Add(albOnEnable);
                        log.Add("UNPK hooked albumScript::OnEnable to disable Canvas.pixelPerfect on Vita");
                        n++;
                    }
                }
            }

            // 7. Cache album page photo PNG decodes: albumScript::Update calls SetStage() every frame
            // during page turns, which previously decoded a 584x330 PNG on every single frame (55-118ms).
            MethodDefinition loadAlbumImg = uiHelper != null ? uiHelper.Methods.FirstOrDefault(m => m.Name == "LoadAlbumImageCached") : null;
            MethodDefinition clearAlbumImg = uiHelper != null ? uiHelper.Methods.FirstOrDefault(m => m.Name == "ClearAlbumImageCache") : null;
            if (albumType != null && loadAlbumImg != null)
            {
                MethodReference loadRef = module.ImportReference(loadAlbumImg);
                foreach (string mName in new[] { "SetStage", "SetupRenderTexture" })
                {
                    MethodDefinition m = albumType.Methods.FirstOrDefault(x => x.Name == mName && x.HasBody);
                    if (m == null) continue;
                    foreach (Instruction ins in m.Body.Instructions)
                    {
                        var mr = ins.Operand as MethodReference;
                        if (ins.OpCode == OpCodes.Call && mr != null && mr.Name == "LoadImage" && mr.Parameters.Count == 2)
                        {
                            ins.Operand = loadRef;
                            changed.Add(m);
                            log.Add("UNPK routed albumScript::" + mName + " LoadImage through LoadAlbumImageCached");
                            n++;
                            break;
                        }
                    }
                }
                if (clearAlbumImg != null)
                {
                    MethodDefinition albOnDisable = albumType.Methods.FirstOrDefault(m => m.Name == "OnDisable" && m.HasBody);
                    if (albOnDisable != null)
                    {
                        ILProcessor il = albOnDisable.Body.GetILProcessor();
                        il.InsertBefore(albOnDisable.Body.Instructions[0], il.Create(OpCodes.Call, module.ImportReference(clearAlbumImg)));
                        changed.Add(albOnDisable);
                        log.Add("UNPK hooked albumScript::OnDisable to clear album image cache");
                        n++;
                    }
                }
            }
        }

        PlatformStubs.CheckStacks(changed, "UNPK", errors);
        if (errors.Count > 0) return n;

        n += PlatformStubs.Prune(module, "Ookii.Dialogs", "UNPK", log, errors);
        n += PlatformStubs.Prune(module, "System.Windows.Forms", "UNPK", log, errors);
        n += PlatformStubs.Prune(module, "Rewired_Windows", "UNPK", log, errors);
        n += PlatformStubs.Drop(module, new[] { "Ookii.Dialogs", "System.Windows.Forms", "Rewired_Windows" }, new[] { "user32" }, "UNPK", log, errors);
        return n;
    }
}

public static class UnpackingPInvokeStubPass
{
    static readonly string[] NativePrefixes = new[]
    {
        "steam_api",
        "sdkencryptedappticket",
        "AkSoundEngine",
        "Rewired_DirectInput",
        "xinput",
        "hid",
        "setupapi",
        "bthprops",
        "user32",
        "Kernel32",
        "kernel32",
        "msvcrt"
    };

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        int n = UnpackingPassHelpers.StubPInvokes(module, NativePrefixes, "UNPK-PINVOKE", log);
        n += UnpackingPassHelpers.RewriteUnmappedDn2CppCalls(module, "UNPK-COMPAT", log);
        n += UnpackingPassHelpers.FixExplicitRefLayouts(module, "UNPK-LAYOUT", log);
        // Prevent Steamworks wrapper guards from throwing when Steam is stubbed.
        TypeDefinition interopHelp = module.GetType("Steamworks.InteropHelp");
        if (interopHelp != null)
        {
            var changed = new HashSet<MethodDefinition>();
            n += PlatformStubs.StubType(module, "Steamworks.InteropHelp", "UNPK-STEAM", changed, log, errors);
        }
        // Redirect SteamRemoteStorage file operations to UnpackingVita.LocalSave (ux0:data/unpacking/saves/).
        TypeDefinition srs = module.GetType("Steamworks.SteamRemoteStorage");
        if (srs != null)
        {
            AssemblyDefinition compat = null;
            try { compat = module.AssemblyResolver.Resolve(AssemblyNameReference.Parse("UnpackingCompat")); } catch { }
            TypeDefinition ls = compat != null ? compat.MainModule.GetType("UnpackingVita.LocalSave") : null;
            if (ls != null)
            {
                var changed = new HashSet<MethodDefinition>();
                string[] names = new[] { "FileWrite", "FileRead", "FileExists", "GetFileSize", "FileDelete", "GetFileCount", "GetFileNameAndSize" };
                foreach (string name in names)
                {
                    MethodDefinition srcM = srs.Methods.FirstOrDefault(m => m.IsStatic && m.HasBody && m.Name == name);
                    MethodDefinition dstM = ls.Methods.FirstOrDefault(m => m.IsStatic && m.Name == name);
                    if (srcM == null || dstM == null || srcM.Parameters.Count != dstM.Parameters.Count) continue;
                    srcM.Body = new MethodBody(srcM) { InitLocals = true };
                    ILProcessor il = srcM.Body.GetILProcessor();
                    for (int p = 0; p < srcM.Parameters.Count; p++)
                        il.Emit(OpCodes.Ldarg, srcM.Parameters[p]);
                    il.Emit(OpCodes.Call, module.ImportReference(dstM));
                    il.Emit(OpCodes.Ret);
                    changed.Add(srcM);
                }
                PlatformStubs.CheckStacks(changed, "UNPK-SAVE", errors);
                log.Add("UNPK-SAVE bridged " + changed.Count + " SteamRemoteStorage methods to UnpackingVita.LocalSave");
                n += changed.Count;
            }
        }
        return n;
    }
}

public static class UnpackingPostProcessStubPass
{
    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var changed = new HashSet<MethodDefinition>();
        int n = 0;
        TypeDefinition ppLayer = module.GetType("UnityEngine.Rendering.PostProcessing.PostProcessLayer");
        if (ppLayer != null)
        {
            // Disable PostProcessLayer on enable and remove OnRenderImage so Unity renders directly to the backbuffer.
            MethodDefinition onEnable = ppLayer.Methods.FirstOrDefault(m => m.Name == "OnEnable" && m.HasBody);
            MethodDefinition onPreCull = ppLayer.Methods.FirstOrDefault(m => m.Name == "OnPreCull" && m.HasBody);
            MethodDefinition onPreRender = ppLayer.Methods.FirstOrDefault(m => m.Name == "OnPreRender" && m.HasBody);
            MethodDefinition onPostRender = ppLayer.Methods.FirstOrDefault(m => m.Name == "OnPostRender" && m.HasBody);
            MethodDefinition onRenderImage = ppLayer.Methods.FirstOrDefault(m => m.Name == "OnRenderImage");
            if (onRenderImage != null)
            {
                ppLayer.Methods.Remove(onRenderImage);
                log.Add("UNPK-PP removed PostProcessLayer::OnRenderImage");
                n++;
            }
            if (onEnable != null) { PlatformStubs.Stub(onEnable); n++; }
            MethodDefinition onDisable = ppLayer.Methods.FirstOrDefault(m => m.Name == "OnDisable" && m.HasBody);
            if (onDisable != null) { PlatformStubs.Stub(onDisable); n++; }
            if (onPreCull != null) { PlatformStubs.Stub(onPreCull); n++; }
            if (onPreRender != null) { PlatformStubs.Stub(onPreRender); n++; }
            if (onPostRender != null) { PlatformStubs.Stub(onPostRender); n++; }
        }
        if (module.GetType("AkInitializer") != null)
            n += PlatformStubs.StubType(module, "AkInitializer", "UNPK-WWISE", changed, log, errors);
        return n;
    }
}

public static class UnpackingCompatPass
{
    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        return UnpackingPassHelpers.RewriteUnmappedDn2CppCalls(module, "UNPK-COMPAT", log);
    }
}

public static class UnpackingWwiseBridgePass
{
    static void Redirect(ModuleDefinition module, MethodDefinition m, MethodDefinition target, int[] argIndices, HashSet<MethodDefinition> changed)
    {
        if (m == null || target == null) return;
        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        for (int i = 0; i < argIndices.Length; i++)
            il.Emit(OpCodes.Ldarg, m.Parameters[argIndices[i]]);
        il.Emit(OpCodes.Call, module.ImportReference(target));
        il.Emit(OpCodes.Ret);
        changed.Add(m);
    }

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        TypeDefinition ak = module.GetType("AkSoundEngine");
        if (ak == null) return 0;

        AssemblyDefinition compat = module.AssemblyResolver.Resolve(AssemblyNameReference.Parse("UnpackingCompat"));
        TypeDefinition rt = compat.MainModule.GetType("UnpackingWwise.Runtime");
        if (rt == null)
        {
            errors.Add("UNPK-WWISE UnpackingWwise.Runtime not found in UnpackingCompat");
            return 0;
        }

        Func<string, MethodDefinition> rtMethod = name => rt.Methods.First(x => x.Name == name);
        var changed = new HashSet<MethodDefinition>();

        foreach (MethodDefinition m in ak.Methods)
        {
            if (!m.IsStatic || !m.HasBody) continue;
            string p0 = m.Parameters.Count > 0 ? m.Parameters[0].ParameterType.FullName : "";
            string p1 = m.Parameters.Count > 1 ? m.Parameters[1].ParameterType.FullName : "";
            string p2 = m.Parameters.Count > 2 ? m.Parameters[2].ParameterType.FullName : "";
            int pc = m.Parameters.Count;

            if (m.Name == "IsInitialized" && pc == 0)
                Redirect(module, m, rtMethod("IsInitialized"), new int[0], changed);
            else if (m.Name == "GetIDFromString" && pc == 1 && p0 == "System.String")
                Redirect(module, m, rtMethod("Hash"), new[] { 0 }, changed);
            else if (m.Name == "GetAkGameObjectID" && pc == 1 && p0 == "UnityEngine.GameObject")
                Redirect(module, m, rtMethod("GetGameObjId"), new[] { 0 }, changed);
            else if (m.Name == "PostEvent" && pc >= 2 && p0 == "System.String" && p1 == "UnityEngine.GameObject")
                Redirect(module, m, rtMethod("PostEventByName"), new[] { 0, 1 }, changed);
            else if (m.Name == "PostEvent" && pc >= 2 && p0 == "System.UInt32" && p1 == "UnityEngine.GameObject")
                Redirect(module, m, rtMethod("PostEventById"), new[] { 0, 1 }, changed);
            else if (m.Name == "StopPlayingID" && pc >= 1 && p0 == "System.UInt32")
                Redirect(module, m, rtMethod("StopPlayingID"), new[] { 0 }, changed);
            else if (m.Name == "StopAll" && pc == 1 && p0 == "System.UInt64")
                Redirect(module, m, rtMethod("StopAll"), new[] { 0 }, changed);
            else if (m.Name == "ExecuteActionOnEvent" && pc >= 3 && p0 == "System.UInt32" && p2 == "UnityEngine.GameObject")
                Redirect(module, m, rtMethod("ExecuteActionOnEvent"), new[] { 0, 1, 2 }, changed);
            else if (m.Name == "SetState" && pc == 2 && p0 == "System.String" && p1 == "System.String")
                Redirect(module, m, rtMethod("SetStateByName"), new[] { 0, 1 }, changed);
            else if (m.Name == "SetState" && pc == 2 && p0 == "System.UInt32" && p1 == "System.UInt32")
                Redirect(module, m, rtMethod("SetStateById"), new[] { 0, 1 }, changed);
            else if (m.Name == "GetState" && pc == 2 && p0 == "System.String" && p1 == "System.UInt32&")
                Redirect(module, m, rtMethod("GetStateByName"), new[] { 0, 1 }, changed);
            else if (m.Name == "SetSwitch" && pc == 3 && p0 == "System.String" && p1 == "System.String" && p2 == "UnityEngine.GameObject")
                Redirect(module, m, rtMethod("SetSwitchByName"), new[] { 0, 1, 2 }, changed);
            else if (m.Name == "SetSwitch" && pc == 3 && p0 == "System.UInt32" && p1 == "System.UInt32" && p2 == "UnityEngine.GameObject")
                Redirect(module, m, rtMethod("SetSwitchById"), new[] { 0, 1, 2 }, changed);
            else if (m.Name == "SetRTPCValue" && pc >= 2 && p0 == "System.String" && p1 == "System.Single")
                Redirect(module, m, rtMethod("SetRTPCByName"), new[] { 0, 1 }, changed);
            else if (m.Name == "SetRTPCValue" && pc >= 2 && p0 == "System.UInt32" && p1 == "System.Single")
                Redirect(module, m, rtMethod("SetRTPCById"), new[] { 0, 1 }, changed);
            else if (m.Name == "GetRTPCValue" && pc == 5 && p0 == "System.UInt32" && m.Parameters[3].ParameterType.FullName == "System.Single&")
                Redirect(module, m, rtMethod("GetRTPCById"), new[] { 0, 3 }, changed);
            else if (m.Name == "Suspend" && pc <= 1)
                Redirect(module, m, rtMethod("Suspend"), new int[0], changed);
            else if (m.Name == "WakeupFromSuspend" && pc == 0)
                Redirect(module, m, rtMethod("Wakeup"), new int[0], changed);
        }

        PlatformStubs.CheckStacks(changed, "UNPK-WWISE", errors);
        log.Add("UNPK-WWISE bridged " + changed.Count + " AkSoundEngine methods to UnpackingWwise.Runtime");
        return changed.Count;
    }
}

static class UnpackingPassHelpers
{
    public static int FixExplicitRefLayouts(ModuleDefinition module, string tag, List<string> log)
    {
        int count = 0;
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            if (!type.IsExplicitLayout) continue;
            bool hasRef = false;
            foreach (FieldDefinition f in type.Fields)
            {
                if (!f.IsStatic && !f.FieldType.IsValueType)
                {
                    hasRef = true;
                    break;
                }
            }
            if (!hasRef) continue;
            type.IsExplicitLayout = false;
            type.IsSequentialLayout = true;
            type.ClassSize = -1;
            type.PackingSize = -1;
            foreach (FieldDefinition f in type.Fields)
            {
                if (!f.IsStatic) f.Offset = -1;
            }
            log.Add(tag + " converted explicit union with GC ref to sequential: " + type.FullName);
            count++;
        }
        return count;
    }
    public static int RewriteUnmappedDn2CppCalls(ModuleDefinition module, string tag, List<string> log)
    {
        int count = 0;
        MethodReference typeGetEnumValues = null;

        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition m in type.Methods)
            {
                if (!m.HasBody) continue;
                var instrs = m.Body.Instructions;
                ILProcessor il = m.Body.GetILProcessor();
                for (int i = 0; i < instrs.Count; i++)
                {
                    Instruction ins = instrs[i];
                    if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                    var mr = ins.Operand as MethodReference;
                    if (mr == null) continue;
                    string fn = mr.FullName;

                    if (fn == "System.Int32 System.Runtime.InteropServices.Marshal::SizeOf(System.Object)" ||
                        fn == "System.Boolean System.Globalization.TextInfo::get_IsRightToLeft()" ||
                        fn == "System.Boolean System.Reflection.Assembly::get_ReflectionOnly()")
                    {
                        ins.OpCode = OpCodes.Pop;
                        ins.Operand = null;
                        il.InsertAfter(ins, il.Create(OpCodes.Ldc_I4_0));
                        i++;
                        count++;
                    }
                    else if (fn == "System.Boolean System.Type::get_IsSerializable()")
                    {
                        ins.OpCode = OpCodes.Pop;
                        ins.Operand = null;
                        il.InsertAfter(ins, il.Create(OpCodes.Ldc_I4_1));
                        i++;
                        count++;
                    }
                    else if (fn == "System.Array System.Enum::GetValues(System.Type)")
                    {
                        if (typeGetEnumValues == null)
                        {
                            TypeReference sysType = mr.Parameters[0].ParameterType;
                            TypeReference sysArray = mr.ReturnType;
                            typeGetEnumValues = new MethodReference("GetEnumValues", sysArray, sysType) { HasThis = true };
                        }
                        ins.OpCode = OpCodes.Callvirt;
                        ins.Operand = typeGetEnumValues;
                        count++;
                    }
                }
            }
        }
        if (count > 0)
            log.Add(tag + " rewrote " + count + " unmapped dn2cpp call(s) in " + module.Assembly.Name.Name);
        return count;
    }
    static bool MatchesPrefix(string modName, string[] prefixes)
    {
        if (string.IsNullOrEmpty(modName)) return false;
        for (int i = 0; i < prefixes.Length; i++)
        {
            if (modName.StartsWith(prefixes[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static int StubPInvokes(ModuleDefinition module, string[] prefixes, string tag, List<string> log)
    {
        int count = 0;
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition m in type.Methods)
            {
                if (!m.IsPInvokeImpl || m.PInvokeInfo == null || m.PInvokeInfo.Module == null)
                    continue;
                string modName = m.PInvokeInfo.Module.Name;
                if (!MatchesPrefix(modName, prefixes))
                    continue;

                // Clear PInvokeInfo before IsPInvokeImpl so Mono.Cecil writes the managed body.
                m.PInvokeInfo = null;
                m.IsPInvokeImpl = false;
                m.IsPreserveSig = false;
                m.ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed;

                var body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = body.GetILProcessor();

                foreach (ParameterDefinition p in m.Parameters)
                {
                    if (!p.IsOut) continue;
                    var byRef = p.ParameterType as ByReferenceType;
                    if (byRef == null) continue;
                    il.Emit(OpCodes.Ldarg, p);
                    il.Emit(OpCodes.Initobj, byRef.ElementType);
                }

                TypeReference ret = m.ReturnType;
                if (ret.FullName == "AKRESULT" || ret.Name == "AKRESULT")
                {
                    // AK_Success = 1 so Wwise init and soundbank loaders succeed cleanly while stubbed.
                    il.Emit(OpCodes.Ldc_I4_1);
                }
                else
                {
                    foreach (Instruction ins in PlatformStubs.Default(body, ret))
                        il.Append(ins);
                }
                il.Emit(OpCodes.Ret);
                m.Body = body;
                count++;
            }
        }

        // Remove unreferenced native module entries after stubbing.
        var used = new HashSet<ModuleReference>();
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition m in type.Methods)
            {
                if (m.PInvokeInfo != null && m.PInvokeInfo.Module != null)
                    used.Add(m.PInvokeInfo.Module);
            }
        }
        foreach (ModuleReference mr in module.ModuleReferences.ToList())
        {
            if (!used.Contains(mr))
                module.ModuleReferences.Remove(mr);
        }

        if (count > 0)
            log.Add(tag + " stubbed " + count + " P/Invoke methods in " + module.Assembly.Name.Name);
        return count;
    }
}
