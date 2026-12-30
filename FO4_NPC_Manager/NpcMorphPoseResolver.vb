Imports System.Globalization
Imports System.IO
Imports System.Drawing
Imports System.Linq
Imports System.Threading
Imports System.Threading.Tasks
Imports FO4_Base_Library
Imports FO4_Base_Library.Canon.CanonInterpretacion
Imports MaterialLib
Imports NiflySharp
Imports NiflySharp.Blocks
Imports OpenTK.Mathematics

''' <summary>Phase 2 of the MainForm split: morph + pose resolution (face/body morph resolvers,
''' FMRS face-bone transforms, body-weight data, race height, merged NPC pose, facial-bone regions).
''' Standalone class, DI. Skeleton LOADING (PrepareSkeleton) + its caches stay in MainForm.
''' See 61-perf-mainform-split.</summary>
Friend NotInheritable Class NpcMorphPoseResolver
    Private ReadOnly _ctx As NpcRenderContext
    ' ⛔ Lleva el ESTADO y no un FormID -- ver el mismo campo en `NpcMaterialResolver`.
    Private ReadOnly _overlay As Func(Of MainForm.NPCVisualState, NPC_Data)
    Private ReadOnly _hostProvider As Func(Of NpcRenderHost)
    Private ReadOnly _appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset)
    ''' <summary>Resolve an LM body-overlay ("tattoo") template by (id, isFemale) — injected from
    ''' MainForm.ResolveOverlayTemplate so the per-gender template cache stays in MainForm (mirrors how
    ''' NpcStateResolver receives AddressOf ResolveLmSkinTemplate). Nothing on an unknown id ⇒ that
    ''' overlay contributes no layer (engine parity: GetTemplateByName null → ForEachOverlayBySlot skips,
    ''' OverlayInterface.cpp:443-448).</summary>
    Private ReadOnly _resolveOverlayTemplate As Func(Of String, Boolean, OverlayTemplate)
    ''' <summary>pre-S7 paso 8 (F1-H5): the session's NpcRecordOverride of a root NPC (MainForm.TryGetNpcRecordOverride), Nothing without one:
    ''' its Height Min / Max go over the drawn base (AlturaDelActor).</summary>
    Private ReadOnly _overrideDeLaSesion As Func(Of UInteger, NpcRecordOverride)
    Friend Sub New(ctx As NpcRenderContext, overlay As Func(Of MainForm.NPCVisualState, NPC_Data), hostProvider As Func(Of NpcRenderHost),
                   appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset),
                   resolveOverlayTemplate As Func(Of String, Boolean, OverlayTemplate),
                   overrideDeLaSesion As Func(Of UInteger, NpcRecordOverride))
        _overrideDeLaSesion = overrideDeLaSesion
        _ctx = ctx
        _overlay = overlay
        _hostProvider = hostProvider
        _appliedPresets = appliedPresets
        _resolveOverlayTemplate = resolveOverlayTemplate
    End Sub

    ''' <summary>Build a face morph resolver for the given NPC visual state.
    ''' Uses MSDK/MSDV morph presets from Chargen.tri (via RACE mapping) and
    ''' FMRI/FMRS face bone transforms (applied via skeleton DeltaTransform).
    ''' Body weight morphs are NOT applied (vanilla uses hardcoded bone scaling, not TRI).</summary>
    Friend Function BuildFaceMorphResolver(state As MainForm.NPCVisualState, renderData As MainForm.PreviewResolutionResult, Optional host As NpcRenderHost = Nothing) As IMorphResolver
        If host Is Nothing Then host = _hostProvider()
        If state Is Nothing Then Return Nothing

        ' "Show other gender" preview: the NPC's chargen vertex morphs are gender-specific (baked against
        ' its own gender's chargen .tri) and don't apply to a default target-gender head, so no face-SHAPE
        ' morphs. FO4 ⇒ resolver entero afuera (su plan es solo forma). SSE ⇒ NO se puede abortar acá: el
        ' SkinnyMorph del weight vive en este plan, es per-actor y aplica a cualquier género (el mesh tri
        ' mergeado es el de la shape mostrada) — abortar dejaba la cabeza en peso neutro mientras el
        ' cuerpo _0/_1 lerpaeaba ⇒ costura. Se sigue con applyChargenMorphs:=False (solo weight).
        Dim genderOverride = host IsNot Nothing AndAlso host.PreviewGenderOverride.HasValue

        ' Get the full NPC_Data for the model source (the NPC whose face we're rendering)
        Dim modelNpcFormID = NpcStateFactory.FaceAppearanceSourceFormID(state)
        Dim npcData = _overlay(state)
        If npcData Is Nothing Then Return Nothing

        ' No morph data at all? Skip — FO4 ONLY (face morphs live in MorphValues; empty ⇒ empty plan).
        ' SSE has NO early-out: un NPC sin chargen (NAM9/NAMA ausentes — p.ej. Dremora) igual recibe el
        ' RACE base morph y el "SkinnyMorph" del weight (el engine aplica ambos sin mirar el chargen:
        ' applier 0x1403C0190 lee actor+0x1FC incondicionalmente), y el bake (BuildFaceMorphPlan) tampoco
        ' gatea por NAM9. Gatear acá dejaba la cabeza en peso neutro mientras el cuerpo _0/_1 sí lerpaeaba
        ' ⇒ costura de cuello en todo weight ≠ 100 (render≠bake y render≠engine). BuildFaceMorphPlanFromNam9
        ' no-opea por canal cuando falta el dato, así que el resolver SSE "vacío" es naturalmente barato.
        Dim isSse = (npcData.Game = Config_App.Game_Enum.Skyrim)
        If Not isSse AndAlso (genderOverride OrElse npcData.Record.MorfosDeCara().Count = 0) Then Return Nothing

        ' Get RACE morph definitions for mapping MSDK keys ? morph names
        Dim raceRec = _ctx.PluginManager.GetRecord(state.RaceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return Nothing
        Dim race = _ctx.ParseRaceCanonCached(raceRec)
        ' MorphValues/MorphPresets/MorphGroups son exclusivos de Fallout 4 — Skyrim no los declara en RACE.
        ' Los tres bloques de morfos de la cara los declara SOLO Fallout 4: sus subrecords son MSID,
        ' MPPI y MPGS. Skyrim declara otra cosa en su lugar (MPAI/MPAV, las variantes de nariz, ceja,
        ' ojo y labio), que no son estas definiciones.
        '
        ' Con Skyrim quedan VACIOS y se sigue: NO se corta la funcion. El plan de morfos tambien lleva
        ' el morfo por peso, que es por actor y aplica a cualquier genero; salir aca deja la cabeza en
        ' peso neutro mientras el cuerpo interpola, y eso es la costura de cuello que documenta el
        ' comentario de arriba. Es tambien lo que hacia la lectura anterior: si el record no traia esos
        ' subrecords, las listas salian vacias y el resolvedor se armaba igual.
        ' Vacias, NO nulas: el modelo anterior declaraba las tres como listas ya construidas, asi que
        ' un record que no traia esos subrecords daba una lista sin elementos. Devolver nulo en su
        ' lugar cambia lo que ve todo lo de abajo.
        Dim raceFo4 = TryCast(race, Canon.RaceFO4)
        Dim morphValueDefs As IReadOnlyList(Of Canon.RaceFO4_MorphValues) =
            New List(Of Canon.RaceFO4_MorphValues)()
        Dim morphPresetDefs As New List(Of RACE_MorphPresetDef)
        Dim morphGroups As New List(Of RACE_MorphGroup)
        If raceFo4 IsNot Nothing Then
            morphValueDefs = raceFo4.MorphValues
            morphPresetDefs = raceFo4.ReadMorphPresetsFlat(state.IsFemale)
            morphGroups = raceFo4.ReadMorphGroups(state.IsFemale)
        End If


        ' Dump raw MSDK/MSDV table from this NPC (to see what keys+weights the record really has).
        ' Cross-reference each key against RACE.MSID (sliders) / MPPI (presets) / MPGS (group sliders)
        ' to show where each morph came from and why it's in the NPC.
        Dim sliderIndexSet As New HashSet(Of UInteger)
        If morphValueDefs IsNot Nothing Then
            For Each mv In morphValueDefs : sliderIndexSet.Add(mv.ValueIndex) : Next
        End If
        Dim presetIndexMap As New Dictionary(Of UInteger, String)
        If morphPresetDefs IsNot Nothing Then
            For Each mp In morphPresetDefs
                If Not presetIndexMap.ContainsKey(mp.Index) Then presetIndexMap(mp.Index) = mp.MorphName
            Next
        End If
        For Each kvp In npcData.Record.MorfosDeCara()
            Dim key = kvp.Key
            Dim value = kvp.Value
            Dim classification As String

            Dim value1 As String = Nothing

            If sliderIndexSet.Contains(key) Then
                Dim mvDef = morphValueDefs.FirstOrDefault(Function(m) m.ValueIndex = key)
                classification = $"SLIDER (RACE.MSID) MSM0='{mvDef.ValueMinName}' MSM1='{mvDef.ValueMaxName}'"
            ElseIf presetIndexMap.TryGetValue(key, value1) Then
                classification = $"PRESET (RACE.MPPI) morphName='{value1}'"
            Else
                classification = "??? (not found in RACE MSID/MPPI for this gender)"
            End If
        Next

        ' Dump RACE morph structure for this gender: how many groups, and within each group how
        ' many presets and what morph name they point to. Shows whether the 4x DefaultFaceType0
        ' belongs to 4 distinct groups (as hypothesized) or something else.
        If morphGroups IsNot Nothing Then
            For Each g In morphGroups
                Dim presetSummary As New System.Text.StringBuilder()
                For k = 0 To g.Presets.Count - 1
                    If k > 0 Then presetSummary.Append(" | ")
                    Dim p = g.Presets(k)
                    presetSummary.Append($"MPPI=0x{p.Index:X8}[MPPN='{p.PresetName}']→MPPM='{p.MorphName}'")
                Next
                Dim slidersSummary As String = ""
                If g.SliderIndices IsNot Nothing AndAlso g.SliderIndices.Count > 0 Then
                    Dim sliderKeys = String.Join(",", g.SliderIndices.Select(Function(k) $"0x{k:X8}"))
                    slidersSummary = $" MPGS=[{sliderKeys}]"
                End If
            Next
        End If

        ' GAME-AWARE toggles: en SSE dos canales viven DENTRO del plan de cara y por eso se pasan acá en vez
        ' de gatearse en el composite — el sculpt per-vértice de RaceMenu (checkbox "Sculpt", análogo del ARMA
        ' SCLP de FO4) y el SkinnyMorph de cabeza/pelo (checkbox "Body weight", que también gatea el _0/_1 del
        ' cuerpo en BuildSseBodyWeightResolver). En FO4 el plan no emite esos canales → los flags son inertes.
        Return New NpcMorphResolver(
            npcData,
            morphValueDefs:=morphValueDefs,
            morphPresetDefs:=morphPresetDefs,
            meshDictKeys:=renderData.MeshDictKeys,
            shapeChargenTriPaths:=renderData.ShapeChargenTriPaths,
            shapeRaceMorphTriPaths:=renderData.ShapeRaceMorphTriPaths,
            shapeMeshMorphTriPaths:=renderData.ShapeMeshMorphTriPaths,
            raceEditorId:=RecordParsers.ResolveMorphRaceEditorId(race, _ctx.PluginManager),
            raceKeywordEditorIds:=RecordParsers.GetRaceKeywordEditorIds(race, _ctx.PluginManager),
            applySculpt:=(host Is Nothing OrElse host.Toggles Is Nothing OrElse host.Toggles.ApplySculpt),
            applyBodyWeight:=(host Is Nothing OrElse host.Toggles Is Nothing OrElse host.Toggles.ApplyBodyWeight),
            applyChargenMorphs:=(Not genderOverride) AndAlso (host Is Nothing OrElse host.Toggles Is Nothing OrElse host.Toggles.ApplyVertexMorphs))
    End Function

    ''' <summary>Returns the effective BodySlide slider dict for an NPC: the overlay preset's
    ''' BodyMorphSliders if one is applied, otherwise an empty dict (vanilla NPCs have no record-
    ''' level BodyMorphs — F4SE-only field).</summary>
    Private Function GetEffectiveBodyMorphSliders(rootNpcFormID As UInteger) As Dictionary(Of String, Single)
        Dim preset = NpcRecordOverlay.OverlayDeAutoria(rootNpcFormID, _appliedPresets)
        If preset IsNot Nothing AndAlso preset.BodyMorphSliders IsNot Nothing Then
            Return preset.BodyMorphSliders
        End If
        Return New Dictionary(Of String, Single)(StringComparer.OrdinalIgnoreCase)
    End Function

    ''' <summary>Build a BodySlide vertex morph resolver for the NPC's effective slider state.
    ''' Returns Nothing when CheckBoxBodyTri is unchecked, when no sliders are active, or when
    ''' there are no shapes — lets MultiMorphResolver short-circuit.
    ''' The CheckBoxBodyTri toggle gates the entire BodySlide vertex-morph layer (BODYTRI .tri
    ''' lookup + slider apply). Unchecked = render exactly as if the JSON had no BodyMorphs key
    ''' for this NPC.</summary>
    Friend Function BuildBodyMorphResolver(state As MainForm.NPCVisualState, renderData As MainForm.PreviewResolutionResult, Optional host As NpcRenderHost = Nothing) As IMorphResolver
        If host Is Nothing Then host = _hostProvider()
        If state Is Nothing OrElse renderData Is Nothing Then Return Nothing
        If Not host.Toggles.BodyTri Then Return Nothing
        Dim sliders = GetEffectiveBodyMorphSliders(state.RootNpcFormID)
        If sliders Is Nothing OrElse sliders.Count = 0 Then Return Nothing
        Return New BodySlideMorphResolver(sliders, renderData.MeshDictKeys)
    End Function

    ''' <summary>Build the SSE vanilla body-weight (_0/_1) vertex-LERP resolver for the NPC.
    ''' SSE-ONLY: returns Nothing for FO4 (which has no _0/_1 weight morph — body weight there is MWGT
    ''' bone-scaling), so the FO4 render path is untouched. The actor weight is NAM7 (SSE "weight" slot;
    ''' FO4 NAM7 is Unused), read from the Traits-source NPC_ (same source that owns NAM7), defaulting to
    ''' 100. The per-shape ARMA _0/_1 flag gate lives inside the resolver. See SSE_BODY_MORPH_PLAN §1.7.</summary>
    Friend Function BuildSseBodyWeightResolver(state As MainForm.NPCVisualState, renderData As MainForm.PreviewResolutionResult, Optional host As NpcRenderHost = Nothing) As IMorphResolver
        If host Is Nothing Then host = _hostProvider()
        If state Is Nothing OrElse renderData Is Nothing Then Return Nothing
        ' Checkbox "Body weight" — el canal SSE del peso (NAM7). Antes se agregaba SIEMPRE al composite, así
        ' que el toggle no hacía nada en Skyrim. Apagarlo ahora deja el cuerpo en peso neutro (y el
        ' SkinnyMorph de la cabeza tampoco se emite — mismo flag, dentro del plan de cara).
        If Not host.Toggles.ApplyBodyWeight Then Return Nothing
        ' Weight (NAM7) rides the Traits bucket → read it from the same source the face appearance uses.
        ' Wrap in the overlay so an Edit Body SSE weight edit (preset.SseWeight → shadow.Nam7Raw) renders
        ' live — same _overlay(...) seam BuildFaceMorphResolver uses for NAM9/NAMA.
        Dim npcData = _overlay(state)
        If npcData Is Nothing Then Return Nothing
        If npcData.Game <> Config_App.Game_Enum.Skyrim Then Return Nothing
        ' Sin NAM7 el peso es 100: es el valor con el que el motor dibuja un actor que no lo declara.
        Dim w = If(npcData.Record.TienePesoDeSkyrim(), npcData.Record.PesoDeSkyrim(), 100.0F)
        Dim t = Math.Max(0.0F, Math.Min(1.0F, w / 100.0F))
        Return New SseBodyWeightMorphResolver(t, state.IsFemale, renderData.MeshDictKeys, renderData.ShapeCandidate, _ctx)
    End Function

    ' The SSE HEAD/HAIR weight morph (formerly BuildSseHeadWeightResolver + SseHeadWeightMorphResolver +
    ' the hardcoded SseHeadWeightDelta table) is now applied inside the FACE morph plan: BuildFaceMorphPlanFromNam9
    ' adds a "SkinnyMorph" channel at frac = 1 - clamp(NAM7/100,0,1), read from each shape's own mesh .tri (merged
    ' by LoadTriForShape). Engine-derived (SkyrimSE.exe applier 0x1403C0190 → 0x140437520), agnostic and race-aware
    ' (femalehead/argonian/khajiit/hairNN each ship their own SkinnyMorph), and shared by render + bake.

    ''' <summary>Resuelve los overlays de cuerpo ("tatuajes") del preset aplicado a
    ''' <see cref="IRenderableShape.OverlayLayers"/> sobre las shapes de PIEL. Es la integracion de render de
    ''' la feature: SETEA las capas directo (a diferencia de los resolvers de morph, que devuelven un
    ''' IMorphResolver) porque una capa de overlay es un pase de material extra, no un delta de vertices.
    ''' <para><b>Modelo del motor</b> (f4ee OverlayInterface): para un slot biped S el motor busca las shapes de
    ''' PIEL de ese slot y, por cada overlay aplicado (en prioridad ASCENDENTE), consulta el material de slot de
    ''' su template; el overlay aporta capa a esa shape solo si el template define material para S. Despues suma
    ''' el offsetUV del preset al del material, multiplica el scaleUV y, en un BGEM tintable, setea el color
    ''' base. Aca se replica eso pre-horneando transform y tinte sobre el material cargado.</para>
    ''' <para><b>Identificacion de shape de piel y slot</b> (la inferencia mas riesgosa): una shape es de PIEL
    ''' cuando su candidate tiene Kind=Skin, o sea que se colecto del ARMO de piel - el analogo directo del
    ''' "clonar las shapes de piel" del motor. Los slots salen de MeshCandidate.SlotMask con bit (N-30) = slot
    ''' biped N. Ademas se exige que el material sea skin-tinted, espejando el gate kType_SkinTint del motor: un
    ''' NIF de ARMO de piel puede traer shapes que no son piel (ojos) y esas no deben recibir overlays.</para>
    ''' <para><b>Limpieza</b>: sin preset aplicado o sin overlays, TODA shape queda con OverlayLayers en Nothing,
    ''' asi que cambiar de NPC no puede filtrar los tatuajes del anterior.</para></summary>
    ''' <param name="host">El host QUE ESTÁ RENDERIZANDO (no <c>_hostProvider()</c>): de él sale
    ''' editor puedan discrepar sobre el pool magic.
    ''' <para>ES OBLIGATORIO. Era <c>Optional</c> "por compat de los call sites que no tienen host a mano", y esa
    ''' compat no existía: los dos call sites lo tenían. El único que lo omitía (el camino live) caía al
    ''' <c>_hostProvider()</c> = el host PRINCIPAL y borraba los overlays magic del preview del editor. Obligatorio,
    ''' el compilador cierra esa trampa para el próximo call site en vez de dejarla esperando.</para></param>
    Friend Sub ResolveOverlayLayers(state As MainForm.NPCVisualState, renderData As MainForm.PreviewResolutionResult,
                                    host As NpcRenderHost)
        If renderData Is Nothing OrElse renderData.Shapes Is Nothing Then Return
        ' The per-entry FO4 layer table belongs to THIS render: start empty in both games.
        SyncLock host.OverlayCapasPorEntrada
            host.OverlayCapasPorEntrada.Clear()
        End SyncLock

        ' GAME-AWARE: SSE (Skyrim) body overlays are RaceMenu path-based (no f4ee template catalog), sourced
        ' from the preset's SSE carrier and synthesized into materials here — a separate code path from the
        ' FO4 template resolution below. The FO4 path stays byte-identical (behind this gate). §3.2/§3.3.
        If Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then
            ResolveSseOverlayLayers(state, renderData, host)
            Return
        End If

        ' Effective overlays for this NPC. Absent preset / HasOverlays=False / empty list ⇒ no tattoos.
        ' (`Has*` = el motor escribiría el canal. Para Overlays el motor hace `RemoveAll` incondicional y
        ' después agrega lo que trae el JSON (CharGenInterface.cpp:587-630, `RemoveAll` :587 antes de mirar la
        ' clave), así que ParseFile deja HasOverlays = True SIEMPRE; False sólo lo ponen el filtro por categoría
        ' (revert) y el editor cuando no reclama el canal — con False se preserva lo previo —
        ' y como los NPCs crudos no tienen overlays de record, «preservar» acá también es «sin tatuajes».)
        Dim overlays As List(Of LooksmenuLoader.OverlayEntry) = Nothing
        If state IsNot Nothing Then
            Dim preset = NpcRecordOverlay.OverlayDeDibujo(state, _appliedPresets)
            If preset IsNot Nothing AndAlso
               preset.HasOverlays AndAlso preset.Overlays IsNot Nothing AndAlso preset.Overlays.Count > 0 Then
                overlays = preset.Overlays
            End If
        End If

        ' No overlays → clear every shape and bail (guarantees no carry-over).
        If overlays Is Nothing OrElse _resolveOverlayTemplate Is Nothing Then
            For Each sh In renderData.Shapes
                If sh IsNot Nothing Then sh.OverlayLayers = Nothing
            Next
            Return
        End If

        ' ORDEN DE ENGANCHE de f4ee (item 2b r19b-07): la ley vive en UN solo lugar (LooksmenuLoader.OrderOverlaysForAttach):
        ' prioridad ascendente, empates por inserción. En FO4 OverlayLayers es ese orden y el DIBUJO lo decide el lib con la ley
        ' de listas del motor (PreviewModel.BuildFo4TechniqueSequences); ver la nota de OrderOverlaysForAttach.
        Dim orderedOverlays = LooksmenuLoader.OrderOverlaysForAttach(overlays)
        ' The player's actor tone over its SkinTint layers (re27 3: PlayerCharacter's base is NPC_ 0x7, 0x140C3EFF0 -> LookupFormByID(7)).
        Dim tonoDelJugador = If(state IsNot Nothing AndAlso state.RootNpcFormID = PlayerBaseFormID, ResolvePlayerEngineSkinTone(state), CType(Nothing, Color?))

        For Each shape In renderData.Shapes
            If shape Is Nothing Then Continue For

            ' Engine membership gate (OverlayInterface.cpp:104 kType_SkinTint, via HasSkinChildren
            ' :832-848): an overlay applies to ANY skin-tinted shape on the matching worn biped slot —
            ' the naked body skin AND the exposed-skin parts of an OUTFIT (e.g. an outfit that leaves
            ' the arms bare). The ONLY membership test is "is this geometry skin-tint?"; fabric / armor
            ' (non-skin-tint) is excluded. The previous extra Kind=Skin restriction was WRONG — it
            ' excluded outfit skin-tint shapes (user-reported: overlays only showed on the naked skin).
            ' The candidate is still needed, but ONLY for its worn SlotMask (which biped slot the item
            ' occupies, so a body overlay lands on body-slot skin, a hand overlay on hand-slot skin).
            Dim cand As MainForm.MeshCandidate = Nothing
            Dim hasCand = renderData.ShapeCandidate.TryGetValue(shape, cand) AndAlso cand IsNot Nothing
            If Not hasCand OrElse Not ShapeIsSkinTinted(shape) Then
                shape.OverlayLayers = Nothing
                If Logger.Enabled Then
                    Dim kindS = If(cand IsNot Nothing, cand.Kind.ToString(), "<none>")
                    Dim tinted = ShapeIsSkinTinted(shape)
                    Logger.LogLazy(Function() $"[OVERLAY-DIAG] skip shape='{shape.ShapeName}' hasCand={hasCand} kind={kindS} skinTinted={tinted}")
                End If
                Continue For
            End If

            ' Biped slot INDICES (0..30 = SlotMask bit positions = overlays.json "slot" values) this skin
            ' shape could be loaded in. NOT slot numbers — the template keys its materials by the index (see
            ' BipedSlotIndicesFromMask). Layers are built for each; the ONE entry that loads the model
            ' (EntradaQueCargaElModelo) is selected by NpcRenderHost.AplicarSlotDeOverlays.
            Dim slotIndices = BipedSlotIndicesFromMask(cand.SlotMask)
            If slotIndices.Count = 0 Then
                shape.OverlayLayers = Nothing
                Continue For
            End If

            Dim porEntrada As New Dictionary(Of Integer, List(Of OverlayMaterialLayer))
            Dim layers As New List(Of OverlayMaterialLayer)
            For Each entry In orderedOverlays
                If entry Is Nothing OrElse String.IsNullOrEmpty(entry.TemplateId) Then Continue For
                Dim tpl = _resolveOverlayTemplate(entry.TemplateId, state.IsFemale)
                If tpl Is Nothing OrElse tpl.SlotMaterials Is Nothing Then
                    If Logger.Enabled Then Logger.LogLazy(Function() $"[OVERLAY-DIAG] template not resolved: id='{entry.TemplateId}' female={state.IsFemale}")
                    Continue For
                End If

                ' One layer per biped-slot-index this shape covers that the template defines a material
                ' for. A skin shape almost always covers a single skin slot (index 3 body / 4-5 hands /
                ' 0 head), but a multi-slot skin ARMA could legitimately add more than one — mirror the
                ' engine, which keys slotMaterial by the (index) slot being processed.
                For Each slotIdx In slotIndices
                    Dim slotMatPath As String = Nothing
                    If Not tpl.SlotMaterials.TryGetValue(CUInt(slotIdx), slotMatPath) Then Continue For
                    If String.IsNullOrEmpty(slotMatPath) Then Continue For

                    Dim layer = BuildOverlayLayer(shape, slotMatPath, entry, NpcSkinColorForF4ee(state), tonoDelJugador)
                    If layer Is Nothing Then Continue For
                    layers.Add(layer)
                    Dim lst As List(Of OverlayMaterialLayer) = Nothing
                    If Not porEntrada.TryGetValue(slotIdx, lst) Then lst = New List(Of OverlayMaterialLayer) : porEntrada(slotIdx) = lst
                    lst.Add(layer)
                Next
            Next

            shape.OverlayLayers = Nothing
            If porEntrada.Count > 0 Then
                SyncLock host.OverlayCapasPorEntrada
                    host.OverlayCapasPorEntrada(shape) = porEntrada
                End SyncLock
            End If
            If Logger.Enabled Then
                Dim layerCount = layers.Count
                Dim idxList = String.Join(",", slotIndices)
                Logger.LogLazy(Function() $"[OVERLAY-DIAG] skin shape='{shape.ShapeName}' slotIdx=[{idxList}] mask=0x{cand.SlotMask:X8} overlays={orderedOverlays.Count} → layers={layerCount}")
            End If
        Next

        ' Select, per shape, the layers of the entry that loads its model (same table as the toggle pass).
        host.AplicarSlotDeOverlays(renderData, NpcMeshCollector.TablaDeDuenosPorSlot(host.ConstruirAdjuntos(renderData).Adjuntos, Config_App.Current.Game))
    End Sub

    ''' <summary>Mirror of the engine kType_SkinTint gate (OverlayInterface.cpp:104): true when the shape's
    ''' resolved material is a skin-tint lighting material. Uses the SAME per-shape signal the app's
    ''' body-texture substitution keys off (NpcMaterialResolver.vb:1039, material.NifShaderType = SkinTint).
    ''' Defensive: any missing material link ⇒ False (a shape without a resolved skin material is not a
    ''' tattoo target).</summary>
    Friend Shared Function ShapeIsSkinTinted(shape As IRenderableShape) As Boolean
        Dim rel = shape.ShapeMaterial
        If rel Is Nothing OrElse rel.material Is Nothing Then Return False
        Return rel.material.IsEngineSkinTint()
    End Function

    ''' <summary>Distinct worn SlotMask of every body-skin shape this NPC actually renders — the set of targets a
    ''' RaceMenu skin override can bind to (a skin override applies to a body-skin shape whose SlotMask intersects
    ''' the override's, ResolveSseOverlayLayers:472). On an all-in-one body (one CBBE mesh covering slots
    ''' 32/33/37) this is a single combined mask, which is why picking Body vs Hands vs Feet all hit the same
    ''' shape; on separate body/hands/feet meshes it is one mask each. The Skin-Overrides editor builds its slot
    ''' picker from this so the choice maps to a real, distinct skin shape instead of a fixed guess.</summary>
    Friend Shared Function BodySkinSlotMasks(renderData As MainForm.PreviewResolutionResult) As List(Of UInteger)
        Dim result As New List(Of UInteger)
        If renderData Is Nothing OrElse renderData.Shapes Is Nothing Then Return result
        Dim seen As New HashSet(Of UInteger)
        For Each shape In renderData.Shapes
            If shape Is Nothing OrElse Not ShapeIsSkinTinted(shape) Then Continue For
            Dim cand As MainForm.MeshCandidate = Nothing
            If Not renderData.ShapeCandidate.TryGetValue(shape, cand) OrElse cand Is Nothing Then Continue For
            If cand.SlotMask = 0UI Then Continue For
            If seen.Add(cand.SlotMask) Then result.Add(cand.SlotMask)
        Next
        Return result
    End Function

    ''' <summary>True for the head (FaceTint shader) — the target of RaceMenu "Face [Ovl{n}]" face-paint overlays.</summary>
    Private Shared Function ShapeIsFace(shape As IRenderableShape) As Boolean
        Dim rel = shape.ShapeMaterial
        If rel Is Nothing OrElse rel.material Is Nothing Then Return False
        Return rel.material.IsEngineFace()
    End Function

    ''' <summary>Is this overlay/skin-override texture present in the load order (loose + BSA)? Uses the same
    ''' normalisation the material loader does (lowercase, backslashes, prepend "textures\") so "present" here
    ''' matches what the renderer can actually load. A missing texture ⇒ skip the overlay instead of flat-filling
    ''' the skin with the missing-texture placeholder.</summary>
    Private Shared Function SseTextureExists(path As String) As Boolean
        If String.IsNullOrWhiteSpace(path) Then Return False
        Dim key = path.Replace("/"c, "\"c).ToLowerInvariant()
        If Not key.StartsWith("textures\") Then key = "textures\" & key
        Return FO4_Base_Library.FilesDictionary_class.Dictionary.ContainsKey(key)
    End Function

    ''' <summary>True when a RaceMenu overlay node name is a FACE overlay ("Face [Ovl{n}]" / "Face [SOvl{n}]").
    ''' Predicado ÚNICO, compartido con el bake (CPU y GPU) y el emisor del script Papyrus — ver
    ''' <see cref="SseOverlayCompositor.IsFaceOverlayNodeName"/>. Cinco caminos decidían "es de cara" por su
    ''' cuenta y no todos coincidían; ahora hay una sola implementación.</summary>
    Private Shared Function SseOverlayIsFaceNode(nodeName As String) As Boolean
        Return SseOverlayCompositor.IsFaceOverlayNodeName(nodeName)
    End Function

    ''' <summary>Enumerate the biped slot INDICES (0..30) set in a SlotMask — i.e. the BIT POSITIONS,
    ''' NOT the actual slot numbers. This is deliberate: overlay templates key their slot materials by
    ''' the value in overlays.json's <c>"slot"</c> field, which is the biped object INDEX 0..30 (the
    ''' engine iterates <c>for i = 0; i &lt; 31</c> and looks up <c>slotMaterial[i]</c> — F4SE
    ''' OverlayInterface.cpp:425-454 / F4EEUpdateOverlays::Run), and that index equals the SlotMask bit
    ''' position (BipedSlots.vb:6-7 — bit (N-30) = biped slot N). So body = bit 3 = index 3 = slot 33,
    ''' hands = bit 4/5 = index 4/5. We MUST return the index (bit position) so it matches the template's
    ''' SlotMaterials keys; returning bit+30 (the slot number 33) never matched key 3 ⇒ no overlay layers.
    ''' Only indices 0..30: the engine's loop is <c>for(i = 0; i &lt; 31; ++i)</c> (OverlayInterface.cpp:897), so bit 31
    ''' (slot 61) never receives an overlay.</summary>
    Private Shared Function BipedSlotIndicesFromMask(slotMask As UInteger) As List(Of Integer)
        Dim result As New List(Of Integer)
        For bit = 0 To 30
            If (slotMask And (1UI << bit)) <> 0UI Then result.Add(bit)
        Next
        Return result
    End Function

    ''' <summary>The layer F4EE builds for one slot of an overlay template over the skin shape: OverlayMaterialLayer.FromF4ee, the
    ''' one owner of F4EE's LoadMaterialData (the material loaded on the skin's NIF with ApplyMaterialData's 3rd argument 1, or, when
    ''' its file does not load, the game's own result plus the frame's warning; then offsetUV / scaleUV / tint as F4EE writes them),
    ''' with the NPC's skin colour (F4EE's npc-&gt;skinColor, NpcSkinColorForF4ee) and, for the player, the actor's skin tone the engine
    ''' writes over it (ResolvePlayerEngineSkinTone). A material file the engine reads without failing is read as the engine reads it
    ''' (MaterialFileReader, re27 1): nothing is swallowed here.</summary>
    Private Shared Function BuildOverlayLayer(skinShape As IRenderableShape, slotMaterialPath As String,
                                              entry As LooksmenuLoader.OverlayEntry, npcSkinColor As Color, actorSkinTone As Color?) As OverlayMaterialLayer
        Return OverlayMaterialLayer.FromF4ee(skinShape, slotMaterialPath, entry.Tint, entry.OffsetUV, entry.ScaleUV, npcSkinColor, actorSkinTone)
    End Function

    ''' <summary>Ola 7h round 4e (re27 2): TESNPC::skinColor (+0x2EA..2ED) as F4EE reads it (OverlayInterface.cpp:210-213): the winning
    ''' record's QNAM (TESNPC::Load 0x14064F230, its QNAM branch 0x1406501D9, each float x 255 truncated - the app's
    ''' state.TextureLightingColor), else (0, 0, 0, 0): the ctor 0x14064E700 calls InitializeData 0x14064ED10 (0x14064ED31), and the
    ''' plugin loader 0x1402EA560 resets the form before each override (ClearData 0x1402EA930, InitializeData 0x1402EA941), so a winning
    ''' override without QNAM leaves 0 even when its master has one.</summary>
    ''' <summary>The PlayerCharacter's base form (re27 3): 0x140C3EFF0 calls LookupFormByID(7) (0x140C3F022..033), casts it to TESNPC
    ''' (0x140C3F051) and sets it as the player's base (vfunc +0x550 -&gt; 0x140C72800 -&gt; SetBaseObject 0x140513A90); the winning
    ''' override of Fallout4.esm's NPC_ 0x00000007 'Player'.</summary>
    Friend Const PlayerBaseFormID As UInteger = &H7UI

    ''' <summary>Ola 7h round 4e (re27 2, re28 3): the skin tone 0x140655910 computes for the PLAYER (its gate 0x1406DF3A0 lets
    ''' formID 7 through), from the player's list [player+0xD00] (the readers pick it for the player's base, 0x1406DF833 ..
    ''' 0x1406F1774, 0x14065598D..992). In the state the app models LooksMenu copied into it the NPC_ 0x7's own list [npc+0x300]
    ''' (0x1403FE7C0 at 0x140BBAFB9 / 0x140BBF3FD / 0x140BBF4FE / 0x140BC1451): the winning record's TETI / TEND with its preset
    ''' (FaceTintInputBuilder.CapasAutoradasDelRecord over _overlay). The first entry whose template is of type 0xC (TintSlot.SkinTone;
    ''' TintesEfectivos.CapasDelSlot over the race's effective tint groups, LmCustomTintLoader.Fusionar): rgb = its colour, alpha =
    ''' trunc(value x 2.55) (0x1424D7290). Without one, the race default the working copy adds (re28 3): (255, 255, 255, 0); a race
    ''' without a skin tone option: (0x80, 0x80, 0x80, 0xFF) (0x140655A5D). A saved game's list (vt[18] 0x140D65BD0) is outside the
    ''' state the app models.</summary>
    Private Function ResolvePlayerEngineSkinTone(state As MainForm.NPCVisualState) As Color
        Dim sinTinte = Color.FromArgb(&HFF, &H80, &H80, &H80)
        Dim npcData = _overlay(state)
        If npcData Is Nothing OrElse npcData.Record Is Nothing Then Return sinTinte
        Dim raceRec = _ctx.PluginManager.GetRecord(state.RaceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return sinTinte
        Dim grupos = LmCustomTintLoader.Fusionar(_ctx.ParseRaceCanonCached(raceRec), state.IsFemale, _ctx.PluginManager)
        For Each tl In grupos.CapasDelSlot(FaceTintInputBuilder.CapasAutoradasDelRecord(npcData.Record), TintSlot.SkinTone)
            ' Fallout4.exe 0x140655A4F mulss [0x1424D7290] = 2.55 -> 0x140655A57 cvttss2si -> 0x140655A6F mov byte [rdi+0x2ED], al: the
            ' low byte of the truncation, NaN / out of range the indefinite's low byte 0 (gd-12 §9, K: the one seat EngineX86; this copy
            ' had no guard and threw OverflowException there).
            Return Color.FromArgb(EngineX86.Cvttss2si(CSng(tl.Value) * 2.55F) And &HFF, tl.Color.R, tl.Color.G, tl.Color.B)
        Next
        ' re28 3: 0x140655910 works on a copy of the list (0x1403FE7C0) to which 0x1403FE970 adds, for every race option missing from it,
        ' the default entry 0x1403FF6D0 (0x1403FEB3A..B7A; [race+0x698+sex*8], 0x1406559B1..9E1): for a skin tone (type 0xC) a palette
        ' entry with colour 0xFFFFFFFF and value 0 (0x1403FF7A2..7C9) - skinColor (255, 255, 255, 0) by 0x140655A25..A57.
        If grupos.BuscarOpcionesPorSlot(TintSlot.SkinTone).Count > 0 Then Return Color.FromArgb(0, 255, 255, 255)
        Return sinTinte
    End Function

    Private Shared Function NpcSkinColorForF4ee(state As MainForm.NPCVisualState) As Color
        Return If(state.HasTextureLighting, state.TextureLightingColor, Color.FromArgb(0, 0, 0, 0))
    End Function

    ''' <summary>Analogo SSE de <see cref="ResolveOverlayLayers"/>: toma los overlays de RaceMenu (por PATH) del
    ''' carrier <see cref="LooksmenuLoader.LooksmenuPreset.SseBodyOverlays"/> del preset aplicado y sintetiza un
    ''' <see cref="OverlayMaterialLayer"/> por cada shape skin-tinted que matchee.
    ''' <para>La pertenencia de shape usa el mismo gate que el camino FO4, pero el match de slot es
    ''' SSE-especifico: el nombre del nodo de overlay (Body/Hands/Feet) mapea a los bits de slot biped que cubre
    ''' y el overlay cae en cualquier shape skin-tinted cuyo SlotMask los intersecte. El orden de dibujo lo da
    ''' <see cref="SseOverlayCompositor.OrderForDraw"/> (clave <see cref="SseOverlayCompositor.DrawOrderKey"/>) =
    ''' el INVERSO del orden de instalacion de skee: [Ovl0] arriba de todo y el pool magic entero al fondo. NO es
    ''' el orden de la lista ni el indice pelado.</para>
    ''' <para>El blend es el MISMO decal coplanar alpha-over que en FO4: el modo de blend no esta en el .jslot.
    ''' Sin preset o con carrier vacio, todas las shapes se limpian.</para></summary>
    Private Sub ResolveSseOverlayLayers(state As MainForm.NPCVisualState, renderData As MainForm.PreviewResolutionResult,
                                        host As NpcRenderHost)
        ' Overlays (tattoos / body-hand-feet-face paint) become alpha-over decal layers here. Skin overrides do NOT:
        ' they are a per-slot texture-set REPLACEMENT on the skin material (skee NIOVTaskUpdateTexture), applied
        ' in place by NpcMaterialResolver.ApplyShapeMaterialOverrides — not a decal on top.
        Dim overlays As List(Of FO4_Base_Library.RaceMenuJslot.JslotOverlayNode) = Nothing
        If state IsNot Nothing Then
            Dim preset = NpcRecordOverlay.OverlayDeDibujo(state, _appliedPresets)
            If preset IsNot Nothing Then
                If preset.SseBodyOverlays IsNot Nothing AndAlso preset.SseBodyOverlays.Count > 0 Then overlays = preset.SseBodyOverlays
            End If
        End If
        ' No overlay decals → clear every shape's overlay layers and bail (skin overrides live on the material now).
        If overlays Is Nothing Then
            For Each sh In renderData.Shapes
                If sh IsNot Nothing Then sh.OverlayLayers = Nothing
            Next
            Return
        End If

        ' skee64 installs a body/hands/feet overlay on the FIRST SkinTint (shader type 5) geometry of the ARMA's
        ' model in scene traversal order (GetFirstShaderType, NifUtils.cpp:900-927), not on every one.
        Dim primeraPiel = PrimeraPielPorCandidato(renderData)
        ' The face layers' slots 1..8: the NPC's headTexture (its own FTST or the preset's; not the race's default), when it has one (OverlayInterface.cpp:558-560).
        Dim headTexture = If(state IsNot Nothing AndAlso state.ExplicitHeadTextureFormID <> 0UI, _ctx.HeadParts.Txst(state.ExplicitHeadTextureFormID), Nothing)
        Dim ranurasDelHeadTexture = If(headTexture Is Nothing, Nothing, AlternateTextureLaw.TextureSetPaths(headTexture))
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode bones [face-layer-textures], subject mutant: the app gives the layer no headTexture.
        If NpcGateMutant.Activo("face-layer-no-head-texture") Then ranurasDelHeadTexture = Nothing
#End If

        For Each shape In renderData.Shapes
            If shape Is Nothing Then Continue For
            Dim cand As MainForm.MeshCandidate = Nothing
            Dim hasCand = renderData.ShapeCandidate.TryGetValue(shape, cand) AndAlso cand IsNot Nothing
            Dim primera As IRenderableShape = Nothing
            Dim isBodySkin = hasCand AndAlso ShapeIsSkinTinted(shape) AndAlso
                             primeraPiel.TryGetValue(cand, primera) AndAlso primera Is shape
            ' The head (FaceTint shader) carries the RaceMenu "Face [Ovl{n}]" overlays (face paint), same decal
            ' mechanism as body tattoos but membership is by node name (Face) not a biped slot — the face isn't
            ' worn on a slot. skee64 g_enableFaceOverlays (OverlayInterface).
            Dim isFace = ShapeIsFace(shape)
            If Not isBodySkin AndAlso Not isFace Then
                shape.OverlayLayers = Nothing
                Continue For
            End If

            Dim layers As New List(Of OverlayMaterialLayer)
            ' Overlays ON TOP, en el ORDEN DE DIBUJO de skee — que es el INVERSO del de instalación: primero todo
            ' el pool MAGIC ([SOvl], que skee engancha último) y ENCIMA el pool normal con [Ovl0] arriba de todo.
            ' NO es la posición en la lista (el jslot puede venir en cualquier orden) y NO es el índice pelado.
            ' La clave única es SseOverlayCompositor.DrawOrderKey y el ordenamiento es OrderForDraw — LA MISMA
            ' función que usa el pliegue (CPU y GPU), así que render y bake no pueden discrepar. Acá había una
            ' SEGUNDA implementación del mismo orden (un OrderBy propio): se fue.
            ' El lib dibuja layers en orden de lista (primero=abajo), así que OrderForDraw ya entrega abajo→arriba.
            ' Body/Hands/Feet van en el shape de slot; Face en el head FaceTint.
            If overlays IsNot Nothing Then
                For Each ov In SseOverlayCompositor.OrderForDraw(overlays)
                    ' Skip an overlay with no texture OR whose texture is not in the load order (loose+BSA): with no
                    ' resolvable diffuse there is nothing to composite, and rendering it would flat-fill the skin
                    ' with the "missing texture" placeholder. Same rule for face and body overlays.
                    If ov Is Nothing OrElse String.IsNullOrEmpty(ov.DiffusePath) OrElse Not SseTextureExists(ov.DiffusePath) Then Continue For
                    Dim applies As Boolean
                    If SseOverlayIsFaceNode(ov.NodeName) Then
                        ' LA CARA TIENE DOS MECANISMOS Y NO SE SOLAPAN (ver SseOverlayCompositor.IsFoldableFaceOverlay):
                        '   Face [Ovl{n}]  (no-magic) ⇒ lo PLIEGA NpcFaceTintResolver dentro del diffuse de la cabeza,
                        '                               igual que el bake ⇒ acá NO va decal.
                        '   Face [SOvl{n}] (magic)    ⇒ NO se pliega nunca ⇒ acá SÍ va decal vivo.
                        ' ESTO ARREGLA UN DOBLE APLICADO REAL Y PREEXISTENTE: los dos caminos leen el MISMO
                        ' `preset.SseBodyOverlays` y los dos corrían sin gate, así que un face-paint normal se
                        ' componía DOS veces en el preview (horneado en el diffuse plegado + decal encima) y salía
                        ' más oscuro/saturado que lo que el bake escribe. El bake nunca tuvo el decal ⇒ era también
                        ' una violación de RENDER == BAKE.
                        applies = isFace AndAlso SseOverlayCompositor.IsSpellOverlay(ov)
                    Else
                        ' skee64 BuildOverlays (OverlayInterface.cpp:709-722): the part's bit must be set in the
                        ' ARMO's biped mask AND in the ARMA's, each on its own (not the app's mixed SlotMask).
                        Dim nodeBits = SseOverlayNodeSlotBits(ov.NodeName)
                        applies = isBodySkin AndAlso nodeBits <> 0UI AndAlso
                                  (cand.ArmoOwnSlotMask And nodeBits) = nodeBits AndAlso
                                  (cand.ArmaOwnSlotMask And nodeBits) = nodeBits
                    End If
                    If Not applies Then Continue For
                    Dim layer = BuildSseOverlayLayer(shape, ov, If(isFace, ranurasDelHeadTexture, Nothing))
                    If layer IsNot Nothing Then layers.Add(layer)
                Next
            End If
            shape.OverlayLayers = If(layers.Count > 0, layers, Nothing)
            If Logger.Enabled Then
                Dim layerCount = layers.Count
                Dim ovN = If(overlays IsNot Nothing, overlays.Count, 0)
                ' `.Count(pred)` NO compila sobre List(Of T): VB resuelve `Count` a la PROPIEDAD antes que a la
                ' extensión de LINQ. Where(...).Count() es la forma que sí toma el predicado.
                Dim spellN = If(overlays Is Nothing, 0, overlays.Where(Function(o) SseOverlayCompositor.IsSpellOverlay(o)).Count())
                ' El conteo de magic viaja CON el resultado: sin eso, "el overlay no aparece" no distingue entre
                ' "no resolvió la textura" y "el slot no le corresponde a esta forma".
                Logger.LogLazy(Function() $"[OVERLAY-SSE] shape='{shape.ShapeName}' mask=0x{cand.SlotMask:X8} overlays={ovN} (magic={spellN}) → layers={layerCount}")
            End If
        Next
    End Sub

    ''' <summary>Per candidate (= one ARMA model), its first engine-SkinTint shape in scene traversal order: skee's choice over the model the
    ''' game loaded (SseOverlayMaterialFactory.SkeeFirstGeometry, SkeeRead.LoadedModel: GetAsBSGeometry after Skyrim SE's loader, Ola SSE S6
    ''' 3.5b, rv-43) - a shape of the candidate and SkinTint (ShapeIsSkinTinted).</summary>
    Private Shared Function PrimeraPielPorCandidato(renderData As MainForm.PreviewResolutionResult) As Dictionary(Of MainForm.MeshCandidate, IRenderableShape)
        Dim result As New Dictionary(Of MainForm.MeshCandidate, IRenderableShape)
        Dim porCand As New Dictionary(Of MainForm.MeshCandidate, List(Of IRenderableShape))
        For Each sh In renderData.Shapes
            If sh Is Nothing Then Continue For
            Dim c As MainForm.MeshCandidate = Nothing
            If Not renderData.ShapeCandidate.TryGetValue(sh, c) OrElse c Is Nothing Then Continue For
            Dim l As List(Of IRenderableShape) = Nothing
            If Not porCand.TryGetValue(c, l) Then l = New List(Of IRenderableShape) : porCand(c) = l
            l.Add(sh)
        Next
        For Each kv In porCand
            Dim nif = kv.Value(0).NifContent
            If nif Is Nothing Then Continue For
            Dim porBloque As New Dictionary(Of NiflySharp.INiShape, IRenderableShape)
            For Each sh In kv.Value
                If sh.NifShape IsNot Nothing AndAlso Not porBloque.ContainsKey(sh.NifShape) Then porBloque(sh.NifShape) = sh
            Next
            Dim elegida = SseOverlayMaterialFactory.SkeeFirstGeometry(nif, SseOverlayMaterialFactory.SkeeRead.LoadedModel,
                                                                    Function(blk)
                                                                        Dim sh As IRenderableShape = Nothing
                                                                        Return porBloque.TryGetValue(blk, sh) AndAlso ShapeIsSkinTinted(sh)
                                                                    End Function)
            If elegida IsNot Nothing Then result(kv.Key) = porBloque(elegida)
        Next
        Return result
    End Function

    ''' <summary>SSE biped-slot bitmask (bit = slot−30) that a RaceMenu overlay node covers. AUTHORITATIVE per
    ''' skee64 (RaceMenu source), NOT reasoned from the slot table: overlays install on the FIXED biped parts
    ''' <c>BGSBipedObjectForm::kPart_Body/Hands/Feet</c> (OverlayInterface.cpp:1055/1069/1083) = SINGLE slots
    ''' 32/33/37 (bits 2/3/7) — never forearms(34)/calves(38). The overlay node-name set is a CLOSED, hardcoded
    ''' list — <c>Body/Hands/Feet/Face/Hair "[Ovl{n}]"</c> + spell <c>"[SOvl{n}]"</c> (OverlayInterface.h:23-46);
    ''' the StartsWith prefix catches both [Ovl] and [SOvl]. Any OTHER node in the .jslot <c>overrides</c> array is
    ''' a non-overlay node-override (custom node transform/texture) and correctly returns 0 (it is not a body
    ''' tattoo, and it is preserved verbatim on save). Face/Hair belong to the face pipeline → 0 here.</summary>
    Private Shared Function SseOverlayNodeSlotBits(nodeName As String) As UInteger
        If String.IsNullOrEmpty(nodeName) Then Return 0UI
        Dim n = nodeName.TrimStart()
        If n.StartsWith("Body", StringComparison.OrdinalIgnoreCase) Then Return (1UI << 2)   ' kPart_Body → slot 32
        If n.StartsWith("Hands", StringComparison.OrdinalIgnoreCase) Then Return (1UI << 3)  ' kPart_Hands → slot 33
        If n.StartsWith("Feet", StringComparison.OrdinalIgnoreCase) Then Return (1UI << 7)   ' kPart_Feet → slot 37
        Return 0UI
    End Function

    ''' <summary>The layer skee64 installs for a RaceMenu overlay (SseOverlayMaterialFactory: the skee template,
    ''' the skin's slots 1..8, the forced alpha / Decal of skee64.ini and the per-layer overrides) - or Nothing when
    ''' skee64 would not install it: its index is beyond the node count the installed ini creates for its pool
    ''' ([Overlays/{zone}] iNumOverlays / iSpellOverlays, main.cpp:774-781 - the node simply does not exist), or its
    ''' template is not installed.</summary>
    Private Shared Function BuildSseOverlayLayer(skinShape As IRenderableShape, ov As FO4_Base_Library.RaceMenuJslot.JslotOverlayNode, headTextureSlots As String()) As OverlayMaterialLayer
        Dim zone = SseCatalogs.ZoneOfNode(ov.NodeName)
        If Not zone.HasValue Then Return Nothing
        Dim idx = SseCatalogs.IndexOfNode(ov.NodeName)
        If idx < 0 OrElse idx >= SseCatalogs.OverlayCount(zone.Value, ov.IsSpell) Then
            Logger.LogLazy(Function() $"[OVERLAY-SSE] '{ov.NodeName}' is beyond the nodes skee64 creates ({SseCatalogs.SkeeIniSource()}): not installed")
            Return Nothing
        End If
        Try
            Return FO4_Base_Library.SseOverlayMaterialFactory.Build(skinShape, ov, SseCatalogs.OverlayInstall(), headTextureSlots)
        Catch ex As Exception
            Logger.LogLazy(Function() $"[OVERLAY-SSE] failed to build overlay '{ov.NodeName}' ({ov.DiffusePath}): {ex.Message}")
            Return Nothing
        End Try
    End Function

    ''' <summary>Build the hair zap resolver from the per-shape ShapeZapHairParts map, gated on the
    ''' "Render headwear" toggle. Returns Nothing when headwear rendering is OFF (the zap must lift so the
    ''' mesh shows whole) or when no shape carries a non-None ZapParts. Also flips shape.ApplyZaps for the
    ''' flagged shapes so the renderer honours the VertexMask=-1 the resolver's zap channel sets.</summary>
    Friend Function BuildHairTopZapResolver(renderData As MainForm.PreviewResolutionResult, host As NpcRenderHost) As HairTopZapResolver
        If renderData Is Nothing Then Return Nothing
        Dim zapParts As New Dictionary(Of IRenderableShape, HairZapParts)()
        ' Render headwear OFF → no zap (la mesh se ve entera, igual que destapar el head part ocluido).
        If host IsNot Nothing AndAlso host.Toggles.RenderHeadwear Then
            For Each kv In renderData.ShapeZapHairParts
                If kv.Key IsNot Nothing AndAlso kv.Value <> HairZapParts.None Then zapParts(kv.Key) = kv.Value
            Next
        End If
        ' ApplyZaps por shape: ON sólo para las shapes que zapeamos ahora. Las demás OFF para que un
        ' toggle previo no deje el flag pegado (la mask se limpia sola en ApplyMorphPlan, pero el flag
        ' de la shape es persistente). Aplica a TODAS las shapes flageables, no sólo las activas.
        For Each kv In renderData.ShapeZapHairParts
            If kv.Key IsNot Nothing Then kv.Key.ApplyZaps = zapParts.ContainsKey(kv.Key)
        Next
        ' [HAIRZAP-DIAG] which shapes carry a non-None ZapParts in the render data, and which made it into
        ' the resolver's zap set (ApplyZaps). A hairline flagged at SelectWinningCandidates but missing
        ' here would mean its shape object diverged between LoadNifShapes and the resolver.
        If Logger.Enabled Then
            For Each kv In renderData.ShapeZapHairParts
                Dim shName = If(kv.Key Is Nothing, "<null>", If(kv.Key.ShapeName, "?"))
                Dim partsVal = kv.Value
                Dim inSet = kv.Key IsNot Nothing AndAlso zapParts.ContainsKey(kv.Key)
                Dim applyZapsVal = kv.Key IsNot Nothing AndAlso kv.Key.ApplyZaps
                Logger.LogLazy(Function() $"[HAIRZAP-DIAG] resolver shape='{shName}' ShapeZapParts={partsVal} inZapSet={inSet} ApplyZaps={applyZapsVal} renderHeadwear={If(host IsNot Nothing, host.Toggles.RenderHeadwear, False)}")
            Next
        End If
        If zapParts.Count = 0 Then Return Nothing
        ' El canal de la raza viaja hasta el recorte por slot: ver HairTopZapResolver._bitTop/_bitLong.
        Return New HairTopZapResolver(zapParts, renderData.HeadHairFirstBit, renderData.HeadHairSecondBit)
    End Function

    ''' <summary>Cache of parsed FacialBoneRegions files per race/gender key (e.g. "HumanRace:female").
    ''' <para>CONCURRENTDICTIONARY, NO Dictionary, y el motivo NO es cosmetico: el bake hornea VARIOS
    ''' NPCs a la vez y esto se pide POR NPC (via BuildCharGen). Un Dictionary en escritura concurrente puede
    ''' PERDER una entrada o colgarse re-hasheando, y perder una entrada aca significa saltear el morph
    ''' FMRS/FMRI ⇒ <b>CARA NEUTRA</b>, distinta en cada corrida. Es el unico race del bake que puede mover
    ''' BYTES de la salida.</para>
    ''' <para>El valor es funcion PURA de (EditorID, genero) —el mismo archivo parseado— asi que dos hilos
    ''' que pierdan la carrera escriben lo MISMO: last-write-wins es byte-neutro y no hace falta candado.</para></summary>
    Private Shared ReadOnly _facialBoneRegionsCache As New Concurrent.ConcurrentDictionary(Of String, FacialBoneRegionsFile)(StringComparer.OrdinalIgnoreCase)

    ''' <summary>Cuantas veces se pidio un <c>&lt;Race&gt;FacialBoneRegions&lt;G&gt;.txt</c> que NO existe en los
    ''' archives (contado UNA vez por raza+genero: la cache actua de latch). Distinto de cero significa que hubo
    ''' razas cuyo morph FMRS/FMRI se salteo y cuya cara pudo salir NEUTRA. Se expone para que un barrido pueda
    ''' reportarlo en vez de que el dato viva solo en el log — un batch con `Logger.Enabled=False` no veria nada.</summary>
    Friend Shared ReadOnly Property FacialBoneRegionsMisses As Integer
        Get
            Return Threading.Volatile.Read(_facialBoneRegionsMisses)
        End Get
    End Property
    Private Shared _facialBoneRegionsMisses As Integer = 0

    ''' <summary>Load and parse the per-race HumanRaceFacialBoneRegions<Gender>.txt JSON file
    ''' for the NPC's OWN gender. Returns Nothing if the file doesn't exist or can't be parsed.
    ''' <para>This is the GENDER CATALOG: the set of regions the editor offers for a race+gender.
    ''' It is NOT the right table to resolve an NPC's FMRI values against — for that use
    ''' <see cref="GetFacialBoneRegionsForFmriResolution"/>, which merges both gender tables
    ''' (see the measured evidence documented there).</para></summary>
    Friend Shared Function GetFacialBoneRegionsForRace(race As Canon.IRace, isFemale As Boolean) As FacialBoneRegionsFile
        If race Is Nothing OrElse String.IsNullOrEmpty(race.EditorID) Then Return Nothing

        Dim genderKey = If(isFemale, "Female", "Male")
        Dim cacheKey = race.EditorID & ":" & genderKey

        Dim cached As FacialBoneRegionsFile = Nothing
        If _facialBoneRegionsCache.TryGetValue(cacheKey, cached) Then Return cached

        ' Build candidate paths. Use race.EditorID as the base name (HumanRace, GhoulRace, etc.)
        Dim dataPath = $"meshes\actors\character\characterassets\{race.EditorID}FacialBoneRegions{genderKey}.txt".ToLowerInvariant()
        Dim loc As FilesDictionary_class.File_Location = Nothing
        If Not FilesDictionary_class.Dictionary.TryGetValue(dataPath, loc) Then
            ' FALLO SILENCIOSO — ya no. Antes esto cacheaba Nothing y volvia mudo: un NPC con entradas
            ' FMRI/FMRS cuya raza no tiene <Race>FacialBoneRegions<G>.txt se come una CARA NEUTRA sin que
            ' nadie se entere. Vanilla solo trae HumanRace / GhoulRace / PowerArmorRace; NO existe
            ' HumanChildRaceFacialBoneRegions{Male,Female}.txt. Hoy es inerte —medido: los 42 NPCs
            ' infantiles tienen FMRI entries = 0— pero un mod que le ponga FMRS a un niño cae justo aca.
            ' Misma familia que el agujero del fallback de morphs de FaceGenBuilder; la diferencia es que
            ' este todavia no muerde.
            ' Se avisa UNA VEZ por (raza, genero): la propia cache actua de latch, asi que no spamea.
            Threading.Interlocked.Increment(_facialBoneRegionsMisses)
            Dim edidM = race.EditorID, gkM = genderKey, pathM = dataPath
            Logger.LogLazy(Function() $"[FBR] MISSING facial-bone-regions file for race '{edidM}' ({gkM}): '{pathM}' is not in the archives. Any FMRS/FMRI morph for this race will be SKIPPED and the face will be written NEUTRAL.")
            _facialBoneRegionsCache(cacheKey) = Nothing
            Return Nothing
        End If

        Try
            Dim bytes = loc.GetBytes()
            ' Dump the raw JSON to a sibling file so we can see exactly what the engine reads
            ' (independent of our parser). Compares against externally-sourced hex IDs to
            ' catch any parser bug. Path: same directory as the log file, named per gender.
            If Logger.Enabled Then
                Try
                    Dim dumpPath = IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, $"fbr_dump_{race.EditorID}_{genderKey}.txt")
                    IO.File.WriteAllBytes(dumpPath, bytes)
                Catch dumpEx As Exception
                End Try
            End If
            Dim parsed = FacialBoneRegionsFile.ParseFromBytes(bytes)
            _facialBoneRegionsCache(cacheKey) = parsed
            Return parsed
        Catch ex As Exception
            _facialBoneRegionsCache(cacheKey) = Nothing
            Return Nothing
        End Try
    End Function

    ''' <summary>Cache of the MERGED (both-gender) FacialBoneRegions table, keyed by race EditorID.
    ''' <para>ConcurrentDictionary por el MISMO motivo que <see cref="_facialBoneRegionsCache"/>: se pide por
    ''' NPC y el bake corre varios NPCs en paralelo. Perder una entrada = FMRI sin resolver = cara neutra.
    ''' El merge es funcion pura de (EditorID, genero) ⇒ last-write-wins es byte-neutro.</para></summary>
    Private Shared ReadOnly _facialBoneRegionsMergedCache As New Concurrent.ConcurrentDictionary(Of String, FacialBoneRegionsFile)(StringComparer.OrdinalIgnoreCase)

    ''' <summary>Tabla contra la que se resuelven los FMRI (IDs de region osea facial) de un NPC: las tablas
    ''' FacialBoneRegions Female Y Male de la raza, mergeadas en un solo mapa ID -> region.
    ''' <para><b>Por que las dos: el ID identifica la TABLA, no el genero del NPC.</b> Los dos JSON por genero de
    ''' una raza usan NAMESPACES DE ID DISJUNTOS (medido sobre HumanRace y GhoulRace de Fallout4.esm, 32 regiones
    ''' cada una, interseccion VACIA).</para>
    ''' <para>⛔ Los rangos observados son EVIDENCIA, NO UNA SPEC, y nada de este codigo ramifica sobre ellos: no
    ''' hay constante de rango ni test numerico. La resolucion es PURAMENTE FILE-DRIVEN - se cargan las dos
    ''' tablas de la raza y se indexa lo que cada archivo declara, asi que un mod con sus propios IDs funciona sin
    ''' cambios. Tampoco es una heuristica de "si falla, probar el otro archivo": el ID designa la tabla.</para>
    ''' <para><b>Por que importa</b> (medido, 10/10 aciertos y 0 falsos positivos sobre 895 controles): diez NPCs
    ''' de Fallout4.esm traen FMRI del namespace del genero OPUESTO. Cargando solo el archivo del genero propio
    ''' fallaban TODOS los lookups, no se aplicaba ninguna deformacion osea y la cabeza salia exactamente neutra
    ''' (desviacion 0,0000-0,0001 contra 0,068-0,290 del CK). Impacto: 83 de 377 shapes. Ningun FormID
    ''' hardcodeado: el trabajo lo hace la union de las tablas shipeadas.</para>
    ''' <para>⛔ SYNC: RENDER == BAKE. Es el unico punto de resolucion, usado por el render en vivo
    ''' (<see cref="BuildFaceBoneTransforms"/>, <see cref="NnamDelActor"/>) y por el bake offline
    ''' (FaceGenBuilder -> FaceGenBuildPipeline.BuildBakeState).</para>
    ''' <para>GAME-AWARE: los JSON de FacialBoneRegions son un mecanismo de FALLOUT 4. En SSE no existen (sus
    ''' morphs de cara vienen de RACE NAM9 / .tri), asi que las dos cargas fallan y esto devuelve Nothing sin
    ''' necesidad de gate.</para>
    ''' <para><b>Desempate explicito</b>: la disjuncion es propiedad de los ARCHIVOS, no algo que se imponga. Si
    ''' una raza modeada compartiera un ID entre sus dos tablas, gana la del genero PROPIO del NPC (se inserta
    ''' segunda y pisa), asi que el peor caso degrada exactamente al comportamiento previo al fix.</para>
    ''' <para>Los archivos ausentes o ilegibles degradan limpio: cada lado es una carga independiente que
    ''' devuelve Nothing sin tirar, asi que con las dos presentes hay union, con una sola esa (PowerArmorRace
    ''' vanilla trae solo la Male) y sin ninguna, Nothing - que todos los callers ya tratan como "sin pose
    ''' osea".</para></summary>
    Friend Shared Function GetFacialBoneRegionsForFmriResolution(race As Canon.IRace, isFemale As Boolean) As FacialBoneRegionsFile
        If race Is Nothing OrElse String.IsNullOrEmpty(race.EditorID) Then Return Nothing

        Dim cacheKey = race.EditorID & ":" & If(isFemale, "Female", "Male") & ":merged"
        Dim cached As FacialBoneRegionsFile = Nothing
        If _facialBoneRegionsMergedCache.TryGetValue(cacheKey, cached) Then Return cached

        Dim own = GetFacialBoneRegionsForRace(race, isFemale)
        Dim other = GetFacialBoneRegionsForRace(race, Not isFemale)

        Dim merged As FacialBoneRegionsFile = Nothing
        If own Is Nothing AndAlso other Is Nothing Then
            merged = Nothing
        ElseIf other Is Nothing OrElse other.Regions Is Nothing OrElse other.Regions.Count = 0 Then
            merged = own                                  ' nothing to add — reuse the parsed instance
        Else
            merged = New FacialBoneRegionsFile()
            ' Opposite-gender namespace first, own gender second, so own gender wins any (unexpected)
            ' ID collision — see the collision policy above.
            For Each kv In other.Regions
                merged.Regions(kv.Key) = kv.Value
            Next
            If own IsNot Nothing AndAlso own.Regions IsNot Nothing Then
                For Each kv In own.Regions
                    merged.Regions(kv.Key) = kv.Value
                Next
            End If
        End If

        _facialBoneRegionsMergedCache(cacheKey) = merged
        Return merged
    End Function

    ''' <summary>Thin instance wrapper over <see cref="FaceBonePoseBuilder.BuildFaceBoneTransforms"/>;
    ''' resolves the overlay-applied NPC + race + regions JSON from the state, then delegates the
    ''' FMRS math to the helper module. Real impl lives in the module so offline bake reuses it.</summary>
    Private Function BuildFaceBoneTransforms(state As MainForm.NPCVisualState) As Poses_class
        If state Is Nothing Then Return Nothing

        Dim modelNpcFormID = NpcStateFactory.FaceAppearanceSourceFormID(state)
        Dim npcData = _overlay(state)
        Dim npcFo4 = TryCast(npcData?.Record, Canon.NpcFO4)
        If npcFo4 Is Nothing OrElse npcFo4.FaceMorphs.Count = 0 Then Return Nothing

        Dim raceRec = _ctx.PluginManager.GetRecord(state.RaceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return Nothing
        Dim race = _ctx.ParseRaceCanonCached(raceRec)

        ' FMRI RESOLUTION → merged both-gender table (disjoint ID namespaces; 10 vanilla NPCs carry
        ' opposite-gender FMRI). See GetFacialBoneRegionsForFmriResolution.
        Dim regionsFile = GetFacialBoneRegionsForFmriResolution(race, state.IsFemale)
        If regionsFile Is Nothing Then Return Nothing

        ' NNAM ("Neck Fat Adjustments Scale") is NOT part of this FMRS face-bone pose anymore — it is
        ' a CK RUNTIME scale of the shared "Neck" bone applied to the live skeleton (head+body), now
        ' pre-S7 paso 11: the scale array's input of the skins that take it (NnamDelActor, PonerArreglosDeEscala).
        Return FaceBonePoseBuilder.BuildFaceBoneTransforms(npcData, regionsFile)
    End Function

    ''' <summary>pre-S7 paso 11 (F1-H4 unidad 5; B3 + B'1 «como el juego»): the NNAM the weight pass gives a skin of this actor, or Nothing
    ''' (FO4_Base_Library.BoneScaleArray.NnamDelActor, the law: re\paso11\nnam_ley.md), from the overlay-applied NPC, the cached RACE and the
    ''' race's regions table of the actor's RAW sex (the engine reads [race + sex*8 + 0x698]: one sex, not the merged table of the FMRI). Before
    ''' (gone): FaceBonePoseBuilder.ComputeNeckNnamScale gave a factor 1 + X * FMIN * posZ for a pose of "Neck" with FMIN &lt;= 0 -&gt; 1, the
    ''' first FMRI of the NPC whose region had a JSON boolean IsNeckRegion, and (1, 1) without one. Skyrim: Nothing (no NNAM).</summary>
    Friend Function NnamDelActor(state As MainForm.NPCVisualState) As System.Numerics.Vector3?
        If state Is Nothing Then Return Nothing
        Dim npcData = _overlay(state)
        If npcData Is Nothing Then Return Nothing
        Dim raceRec = _ctx.PluginManager.GetRecord(state.RaceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return Nothing
        Dim race = _ctx.ParseRaceCanonCached(raceRec)
        Dim raceFo4 = TryCast(race, Canon.RaceFO4)
        If raceFo4 Is Nothing Then Return Nothing
        Return BoneScaleArray.NnamDelActor(TryCast(npcData.Record, Canon.NpcFO4), raceFo4, state.IsFemale,
                                           GetFacialBoneRegionsForRace(race, state.IsFemale))
    End Function

    ''' <summary>pre-S7 paso 11 (F1-H4 unidades 3 y 4; A2 de peso y A'' «como el juego»; revisor ronda 11, rev11-01): the actor's WEIGHT MAP
    ''' (FO4_Base_Library.BoneScaleArray.MapaDePeso, the engine's 0x140651AC0: the race's Bone Data of the raw sex - the woman without her own
    ''' weight rows takes the man's, 0x14068B240 -, the MRSV region by the bone's name), the input of every skin's scale array
    ''' (FO4_Base_Library.BoneScaleArray). Never Nothing in Fallout 4: the five callers of the weight pass 0x140651E20 always pass a map
    ''' (out\emu_bsa_para_propuesta.md §4); a race without weight Bone Data gives an EMPTY map (no table: it adds nothing but does not cut the
    ''' array, so the NNAM and the sculpt still go - A''). The weights are the NPC's as stored (state.WeightThin/Muscular/Fat after the race
    ''' fallback): the engine takes MWGT as it is unless it is the FLT_MAX "default" (0x14065A50A..555), with no threshold.
    ''' <paramref name="pesoEnabled"/> = the view's «Apply body weight» (the app's toggle): off gives the empty map. Skyrim: Nothing (no array).</summary>
    Friend Function MapaDePesoDelActor(state As MainForm.NPCVisualState, pesoEnabled As Boolean) As Dictionary(Of String, System.Numerics.Vector3)
        If Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then Return Nothing
        Dim vacio As New Dictionary(Of String, System.Numerics.Vector3)(StringComparer.OrdinalIgnoreCase)
        If state Is Nothing OrElse Not pesoEnabled Then Return vacio
        Dim npcData = _overlay(state)
        If npcData Is Nothing Then Return vacio
        Dim raceRec = _ctx.PluginManager.GetRecord(state.RaceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return vacio
        Dim raceFo4 = TryCast(_ctx.ParseRaceCanonCached(raceRec), Canon.RaceFO4)
        If raceFo4 Is Nothing Then Return vacio
        Return BoneScaleArray.MapaDePeso(raceFo4, state.IsFemale, state.WeightThin, state.WeightMuscular, state.WeightFat,
                                         npcData.Record.ValoresDeRegionCorporal())
    End Function

    ''' <summary>pre-S7 paso 11 (F1-H4; propuesta_pre_s7.md §2.10.5): THE SCALE ARRAY OF EACH SKIN of the actor, as the weight pass of Fallout
    ''' 4 leaves it ([skin+0x50], read by the palette 0x14182E190 - SkinningHelper.PaletaDelMotor): who receives what by
    ''' FO4_Base_Library.BipedScaleTargets.Resolver (the declarant, the biped list, the rule per geometry), and each skin's array by
    ''' FO4_Base_Library.BoneScaleArray.Construir with the actor's weight map, the NNAM (NnamDelActor) when the geometry takes it, and the
    ''' declarant's sculpt map of the raw sex when the geometry takes it. Written on each shape by IRuntimeSkinOverride.PonerEscalaPorHueso;
    ''' a shape without a skin or without an array gets Nothing. The one seat for the view, the bake and the tools.
    ''' <para>The app's toggles (the view's checkboxes, not the engine): <paramref name="pesoEnabled"/> «Apply body weight» gates the weight
    ''' map and the NNAM (as before: the NNAM went with that checkbox); <paramref name="sculptEnabled"/> «Apply sculpt» gates the sculpt.</para>
    ''' Replaces the per-ARMA skeletons, the Morph layer of weight / NNAM / sculpt and the NNAM compensation of Neck's children.</summary>
    Friend Sub PonerArreglosDeEscala(state As MainForm.NPCVisualState,
                                     piezas As IReadOnlyList(Of BipedScaleTargets.PiezaPuesta),
                                     formas As IReadOnlyList(Of (Forma As IRenderableShape, Pieza As Integer)),
                                     pesoEnabled As Boolean, sculptEnabled As Boolean)
        If formas Is Nothing OrElse formas.Count = 0 Then Return
        Dim mapaPeso = MapaDePesoDelActor(state, pesoEnabled)
        Dim sinArreglo = mapaPeso Is Nothing
#If DEBUG Then
        ' mutant peso-en-la-pose: the weight goes in the pose (BuildMergedNpcPose), no array
        If NpcGateMutant.Activo("peso-en-la-pose") Then sinArreglo = True
#End If
        If sinArreglo Then
            For Each f In formas
                TryCast(f.Forma, IRuntimeSkinOverride)?.PonerEscalaPorHueso(Nothing)
            Next
            Return
        End If
        Dim nnam = If(pesoEnabled, NnamDelActor(state), CType(Nothing, System.Numerics.Vector3?))
        Dim esMujer = state IsNot Nothing AndAlso state.IsFemale
        Dim geos As New List(Of BipedScaleTargets.Geometria)(formas.Count)
        For Each f In formas
            geos.Add(New BipedScaleTargets.Geometria With {.Pieza = f.Pieza, .Nif = f.Forma?.NifContent, .Forma = f.Forma?.NifShape})
        Next
        Dim receptores = BipedScaleTargets.Resolver(piezas, geos, esMujer)
        Dim sculptPorArma As New Dictionary(Of UInteger, Dictionary(Of String, System.Numerics.Vector3))
        For i = 0 To formas.Count - 1
            Dim dueno = TryCast(formas(i).Forma, IRuntimeSkinOverride)
            If dueno Is Nothing Then Continue For
            Dim rec = receptores(i)
            If Not rec.Peso Then dueno.PonerEscalaPorHueso(Nothing) : Continue For
            Dim sculpt As Dictionary(Of String, System.Numerics.Vector3) = Nothing
            If sculptEnabled AndAlso rec.Sculpt IsNot Nothing AndAlso Not sculptPorArma.TryGetValue(rec.Sculpt.FormID, sculpt) Then
                sculpt = BipedScaleTargets.SculptDelSexo(rec.Sculpt, esMujer)
                sculptPorArma(rec.Sculpt.FormID) = sculpt
            End If
            Dim nombres = formas(i).Forma.ShapeBones.Select(Function(b) b?.Name?.String).ToList()
            dueno.PonerEscalaPorHueso(BoneScaleArray.Construir(nombres, mapaPeso, If(rec.Nnam, nnam, Nothing), sculpt))
        Next
    End Sub

    ''' <summary>pre-S7 paso 8 (F1-H5; propuesta_pre_s7.md 2.10.6): the drawn actor's scale - FO4_Base_Library.ActorHeightLaw.Factor (the law)
    ''' over Height Min / Max chosen HERE, the app's part: the body editor's pending edit (the editor host's state,
    ''' NPCVisualState.AlturaDelEditorMin / Max), over the session's NpcRecordOverride of the root NPC, over the drawn base
    ''' (NPCVisualState.RecordBase, the Traits bucket already resolved by the template) - each side by itself, as the subrecord it will be
    ''' in the plugin (NpcRecordOverrideApplier writes NAM6 / NAM4), then as the engine loads it (ActorHeightLaw.AlturasDelNpc). The race:
    ''' the drawn one with the raw sex; the player is the root NPC 7; the reference's scale is 1 (NPC Manager draws the NPC base, no
    ''' reference: propuesta 2.10.6, analisis_huesos 6.3).</summary>
    Private Function AlturaDelActor(state As MainForm.NPCVisualState) As Single
        Dim juego = If(Config_App.Current Is Nothing, Config_App.Game_Enum.Fallout4, Config_App.Current.Game)
        If state Is Nothing Then Return ActorHeightLaw.Factor(Nothing, False, False, 1.0F, 1.0F, 1.0F, juego)
        Dim race As Canon.IRace = Nothing
        ' servoarmadura: the race height is the race the view uses (0x1404FF88D -> 0x14065A450, re.md §4: 1.0 inside, for both sexes)
        Dim raza = NpcStateFactory.RazaDeLaVista(state)
        If raza <> 0UI Then
            Dim raceRec = _ctx.PluginManager.GetRecord(raza)
            If raceRec IsNot Nothing AndAlso raceRec.Header.Signature = "RACE" Then race = _ctx.ParseRaceCanonCached(raceRec)
        End If
        Dim baseRec = state.RecordBase?.Record
        Dim nam6 As Single? = If(baseRec IsNot Nothing AndAlso baseRec.TieneAltura(), baseRec.Altura(), CType(Nothing, Single?))
        Dim nam4 As Single? = If(baseRec IsNot Nothing AndAlso baseRec.TieneAlturaMaxima(), baseRec.AlturaMaxima(), CType(Nothing, Single?))
        Dim ov = _overrideDeLaSesion?.Invoke(state.RootNpcFormID)
        If ov IsNot Nothing Then
            If ov.HeightMin.HasValue Then nam6 = ov.HeightMin
            If ov.HeightMax.HasValue Then nam4 = ov.HeightMax
        End If
        If state.AlturaDelEditorMin.HasValue Then nam6 = state.AlturaDelEditorMin
        If state.AlturaDelEditorMax.HasValue Then nam4 = state.AlturaDelEditorMax
        Dim h = ActorHeightLaw.AlturasDelNpc(nam6, nam4, juego)
        Return ActorHeightLaw.Factor(race, state.IsFemale, state.RootNpcFormID = 7UI, h.Min, h.Max, 1.0F, juego)
    End Function

    ''' <summary>Arma la pose mergeada del NPC: la altura en la raiz (F1-H5), el FMRS de la cara y, en Skyrim, los node transforms de RaceMenu.
    ''' pre-S7 paso 11 (F1-H4 unidad 4; A2 de peso, B3 + B'1, A'' «como el juego»): el peso, la NNAM y el sculpt del ARMA ya NO van en la pose
    ''' (la capa Morph, que se heredaba a los hijos y pedia la compensacion de los hijos de Neck y un esqueleto por ARMA): son el arreglo de
    ''' escala de cada skin en la paleta (<see cref="PonerArreglosDeEscala"/>), que ningun hijo hereda, como el motor (<c>0x14182E190</c>).
    ''' <para>Las fuentes escriben campos DISJUNTOS de <c>PoseTransformData</c> (la altura a Scale de la raiz, el FMRS a T y Filas, los node
    ''' transforms de SSE a su TRS); <c>PoseMath.MergePoses</c> loguea si alguna vez colisionan: es un canario.</para></summary>
    ''' <param name="faceMorphsEnabled">FO4: checkbox "Bone morphs (FMRS)" (y "sin gender override").</param>
    ''' <param name="nodeTransformsEnabled">SSE: el MISMO checkbox, que alla rotula "Node transforms (RaceMenu)"
    ''' y gatea los node transforms de NiOverride. Default True = sin gatear, para callers no-UI.</param>
    Friend Function BuildMergedNpcPose(state As MainForm.NPCVisualState, renderData As MainForm.PreviewResolutionResult,
                                        faceMorphsEnabled As Boolean,
                                        skeleton As SkeletonInstance,
                                        Optional nodeTransformsEnabled As Boolean = True) As Poses_class
        ' pre-S7 paso 8 (F1-H5): the actor's scale on the skeleton file's root (ActorHeightLaw.Pose), the 3D root where the engine writes it
        Dim racePose = ActorHeightLaw.Pose(AlturaDelActor(state), skeleton?.NombreDeLaRaiz)

        Dim fmrsPose As Poses_class = Nothing
        If faceMorphsEnabled Then
            fmrsPose = BuildFaceBoneTransforms(state)
        End If

        ' SSE RaceMenu NiOverride node transforms (body-scale sliders), gateado por el checkbox "Node transforms (RaceMenu)".
        Dim sseNodePose As Poses_class = If(nodeTransformsEnabled, BuildSseNodeScalePose(state, renderData, skeleton), Nothing)

#If DEBUG Then
        ' mutant peso-en-la-pose (pre-S7 paso 16, the sweep over every race): the app before paso 11 for an actor without over-armor - the weight as the
        ' pose's scale of each bone, which its children inherit, and no NNAM nor sculpt on its pieces
        If NpcGateMutant.Activo("peso-en-la-pose") Then
            Dim mapa = MapaDePesoDelActor(state, True)
            If mapa IsNot Nothing Then
                Dim pesoPose As New Poses_class With {.Name = "weight", .Source = Poses_class.Pose_Source_Enum.WardrobeManager, .Transforms = New Dictionary(Of String, PoseTransformData)(StringComparer.OrdinalIgnoreCase)}
                For Each kv In mapa
                    If skeleton IsNot Nothing AndAlso skeleton.SkeletonDictionary.ContainsKey(kv.Key) Then pesoPose.Transforms(kv.Key) = New PoseTransformData With {.ScaleX = 1.0F, .ScaleY = kv.Value.Y, .ScaleZ = kv.Value.Z}
                Next
                Return PoseMath.MergePoses(racePose, pesoPose, fmrsPose, sseNodePose)
            End If
        End If
#End If
        Return PoseMath.MergePoses(racePose, fmrsPose, sseNodePose)
    End Function

    ''' <summary>Build the SSE RaceMenu node-transform pose from the applied preset's SseNodeTransforms: one
    ''' PoseTransformData per named skeleton bone carrying the full TRS — uniform scale (key 30), translation
    ''' (key 31 → X/Y/Z) and rotation (key 32 → the axis-angle Yaw/Pitch/Roll the WardrobeManager pose source
    ''' feeds straight into BSRotationToMatrix33).
    ''' <para>DECÍA "reproducing the .jslot's 3×3 matrix exactly" y hay que acotarlo: el pose sólo puede llevar
    ''' AXIS-ANGLE (<c>PoseTransformData</c> no tiene campo de matriz), mientras el <c>.jslot</c> y el ESP re-emiten
    ''' la matriz CRUDA cuando la hay. Reproduce la matriz exactamente para toda rotación propia — incluida la de
    ''' 180°, desde que <c>Matrix33ToBSRotation</c> saca bien ese eje. Lo que NO puede reproducir es una REFLEXIÓN
    ''' (det = −1), que no es una rotación y no tiene axis-angle: ahí el preview muestra la rotación más cercana y
    ''' el archivo/ESP llevan la reflexión. Ningún preset del corpus instalado trae rotación, así que el caso está
    ''' razonado y no medido; el arreglo, si aparece, es un campo de matriz en <c>PoseTransformData</c>.</para> This matches
    ''' skee's Impl_UpdateNodeAllTransforms, which composes finalLocal = baseTransform · (pos·scale·rot) — the
    ''' render's MorphDeltaTransform layer is exactly that override transform. Nothing on FO4 / when no
    ''' non-identity transforms.
    ''' <para>pre-S7 paso 13 (F1-H6; E1 «como el juego», 3-dec): skee writes the node once per event, and with a clip the engine's pose
    ''' writer rewrites the rotation and translation of every bone of the rig on each pass and never the scale (Skyrim SE 0x140BDFA20): on
    ''' an animated bone only this transform's scale survives. The pose session takes this layer into the base of its deltas
    ''' (HkxPoseImportSession.ArmarPose, NodoConservado.Conservada); at rest, without a clip, the whole transform shows (rev-01, «Referencia,
    ''' como hoy»).</para></summary>
    Private Function BuildSseNodeScalePose(state As MainForm.NPCVisualState, renderData As MainForm.PreviewResolutionResult,
                                           skeleton As SkeletonInstance) As Poses_class
        If state Is Nothing OrElse Config_App.Current Is Nothing OrElse Config_App.Current.Game <> Config_App.Game_Enum.Skyrim Then Return Nothing
        Dim preset = NpcRecordOverlay.OverlayDeDibujo(state, _appliedPresets)
        If preset Is Nothing Then Return Nothing
        Dim nts = preset.SseNodeTransforms
        If nts Is Nothing OrElse nts.Count = 0 Then Return Nothing
        ' pre-S7 paso 8 (user decision of 9-dic, «como RaceMenu»): a node takes the preset's transform only when skee finds its base - in the
        ' race's skeleton file for the actor's sex or in an EXTN skeleton of the actor's 3D (FO4_Base_Library.SkeeNodeTransformLaw). The 3D's
        ' objects: the skeleton file's nodes and, of each worn model, its root and the root's geometries (the attach unlinks the root's other
        ' children, Skyrim SE 0x14021D504..55B).
        Dim rutaDeLaRaza As String = Nothing
        If state.RaceFormID <> 0UI Then
            Dim raceRec = _ctx.PluginManager.GetRecord(state.RaceFormID)
            Dim race = If(raceRec IsNot Nothing AndAlso raceRec.Header.Signature = "RACE", _ctx.ParseRaceCanonCached(raceRec), Nothing)
            If race IsNot Nothing Then rutaDeLaRaza = If(state.IsFemale, race.FemaleSkeletalModel, race.MaleSkeletalModel)
        End If
        Dim extn = SkeeNodeTransformLaw.EsqueletosExtn(SkeeNodeTransformLaw.ObjetosDelActor(skeleton?.Skeleton,
                                                       If(renderData?.CandidateNif?.Values, Enumerable.Empty(Of Nifcontent_Class_Manolo)())))
        Dim cargar = Function(p As String) FilesDictionary_class.GetBytes(p)
        Dim pose As New Poses_class With {
            .Name = "SSE Node Transform",
            .Source = Poses_class.Pose_Source_Enum.WardrobeManager,
            .Transforms = New Dictionary(Of String, PoseTransformData)(StringComparer.OrdinalIgnoreCase)
        }
        For Each nt In nts
            If nt Is Nothing OrElse String.IsNullOrEmpty(nt.NodeName) Then Continue For
            ' Skip a node whose whole TRS is identity (1.0 scale / 0 offset / 0 rotation) — a no-op layer.
            If nt.IsIdentity Then Continue For
            If Not SkeeNodeTransformLaw.TieneBase(nt.NodeName, rutaDeLaRaza, extn, cargar) Then
                Dim nL = nt.NodeName
                Logger.LogLazy(Function() $"[SKEE-BASE] node '{nL}': no base in the race's skeleton file nor in an EXTN skeleton - RaceMenu does not move it")
                Continue For
            End If
            Dim td As New PoseTransformData()
            If nt.HasScale Then td.Scale = nt.Scale                       ' uniform scale (key 30)
            If nt.HasPosition Then td.X = nt.PosX : td.Y = nt.PosY : td.Z = nt.PosZ   ' translation (key 31)
            If nt.HasRotation Then td.Yaw = nt.RotX : td.Pitch = nt.RotY : td.Roll = nt.RotZ  ' rotation axis-angle (key 32)
            pose.Transforms(nt.NodeName) = td
        Next
        If pose.Transforms.Count = 0 Then Return Nothing
        Return pose
    End Function

End Class
