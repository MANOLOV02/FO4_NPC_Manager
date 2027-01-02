Imports System.Globalization
Imports System.IO
Imports System.Drawing
Imports System.Linq
Imports System.Threading
Imports System.Threading.Tasks
Imports FO4_Base_Library
Imports MaterialLib
Imports NiflySharp
Imports NiflySharp.Blocks
Imports OpenTK.Mathematics
Imports FO4_Base_Library.Canon.CanonInterpretacion

''' <summary>Pipeline de CANDIDATOS del preview: recolecta (ARMO/OTFT/head parts/chunks de robot) →
''' resuelve conflicto de slots y oclusión por headwear → carga los NIF y aplica los overrides de material
''' por shape.
''' <para>Datos y parsing puros: NADA de WinForms ni de GL acá, porque corre en el Task de render. La
''' orquestación y el esqueleto se quedan en MainForm. Ver 61-perf-mainform-split.md.</para></summary>
Friend NotInheritable Class NpcMeshCollector
    Private ReadOnly _ctx As NpcRenderContext
    Private ReadOnly _materialResolver As NpcMaterialResolver
    Private ReadOnly _stateResolver As NpcStateResolver

    ''' <summary>Caché por malla de <see cref="CandidateTagsEnCanal"/>, con la clave de mallas ya
    ''' normalizada. ⛔ Guarda los tags CRUDOS de la malla —propiedad del archivo, estable entre NPC— y NO
    ''' el resultado recortado: el recorte depende del CANAL, que sale de la raza y del tipo de head part,
    ''' así que dos razas o dos tipos comparten la misma entrada de caché y cada uno recorta al salir.</summary>
    Private ReadOnly _candidateTagsEnCanalCache As New Dictionary(Of String, UInteger)(StringComparer.OrdinalIgnoreCase)

    ''' <summary>Per-mesh cache for CandidatePartitionSlotMask (Skyrim head-part occlusion). Same shape/
    ''' lifetime as <see cref="_candidateTagsEnCanalCache"/>: the BSDismemberSkinInstance partition set is a
    ''' property of the mesh file alone, stable across NPCs sharing the mesh.</summary>
    Private ReadOnly _candidatePartitionSlotMaskCache As New Dictionary(Of String, UInteger)(StringComparer.OrdinalIgnoreCase)

    Public Sub New(ctx As NpcRenderContext, materialResolver As NpcMaterialResolver,
                   stateResolver As NpcStateResolver)
        _ctx = ctx
        _materialResolver = materialResolver
        _stateResolver = stateResolver
    End Sub

    ''' <summary>Servoarmadura (§11.1): whether an ARMO is a power armor piece (PowerArmorArmorKeyword_DO's keyword, LeyDeServoarmadura), for its
    ''' display category: every such piece obeys the «Armor» box, whatever its slot.</summary>
    Private Function EsDeServoarmadura(armo As Canon.IArmo) As Boolean
        If Config_App.Current Is Nothing OrElse Config_App.Current.Game <> Config_App.Game_Enum.Fallout4 Then Return False
        Return LeyDeServoarmadura.EsDeServoarmadura(armo, LeyDeServoarmadura.Objetos(_ctx.PluginManager).KeywordDeArmadura)
    End Function

    ''' <summary>EL discriminador de FaceGen, engine-faithful: <c>RACE.DATA</c> bit 0x2 "FaceGen Head".
    ''' Con el bit claro, ninguno de los dos motores construye cabeza. Ver 40-bake-leyes-fo4.md.
    ''' <para>NO confundirlo con "¿existe el FaceGeom horneado?": aguas abajo del gate el motor elige
    ''' entre cargar el NIF horneado o armar la cabeza desde head parts, así que la ausencia del NIF elige
    ''' RAMA, no apaga el FaceGen. Usar esa heurística dejaba el insumo <c>_faceBones</c> sin recolectar y
    ''' los sliders de Bone Regions del editor no hacían nada.</para>
    ''' <para>Misma regla que el botón Edit Face y que el bake, pero acá vía el cache de razas del render
    ''' para no re-parsear el RACE en el hot path de la selección de NPC.</para></summary>
    Private Function RaceBuildsFaceGenHead(state As MainForm.NPCVisualState) As Boolean
        Dim race = RazaDe(state)
        ' DATA\Flags\FaceGen Head: mismo bit, declarado por cada juego con su propio nombre generado.
        Dim raceFo4 = TryCast(race, Canon.RaceFO4)
        If raceFo4 IsNot Nothing Then Return raceFo4.DataFlagsFaceGenHead
        Dim raceSse = TryCast(race, Canon.RaceSSE)
        If raceSse IsNot Nothing Then Return raceSse.FlagsFaceGenHead
        Return False
    End Function

    ''' <summary>The RACE of <paramref name="state"/>, by the render's race cache; Nothing without one.</summary>
    Private Function RazaDe(state As MainForm.NPCVisualState) As Canon.IRace
        If state Is Nothing OrElse state.RaceFormID = 0UI Then Return Nothing
        Dim raceRec = _ctx.PluginManager.GetRecord(state.RaceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return Nothing
        Return _ctx.ParseRaceCanonCached(raceRec)
    End Function

    Friend Function ResolvePreviewVariant(previewVariant As MainForm.PreviewVariantDefinition) As MainForm.PreviewResolutionResult
        Dim result As New MainForm.PreviewResolutionResult()
        If previewVariant Is Nothing OrElse previewVariant.State Is Nothing Then Return result
        Dim state = previewVariant.State


        result.Warnings.AddOnce(previewVariant.Warnings)
        result.SkeletonKey = _stateResolver.ResolveSkeletonKey(previewVariant.State, result.Warnings)

        ' the last shader put on the body is the one it has (0x14026D4E0)
        If previewVariant.ShowsEffects Then
            Dim puestos = state.AbilityVisuals.Where(Function(v) v.Shown AndAlso v.Shader <> 0UI).Select(Function(v) ActorEffectShader.FromRecord(v.Shader, _ctx.PluginManager)).Where(Function(x) x IsNot Nothing).ToList()
            result.ActorShader = If(puestos.LastOrDefault(Function(x) x.OnTheBody), puestos.LastOrDefault())      ' one with bit 0 puts nothing on: it does not take the place of another (0x1405E0D55)
        End If

        ' pre-S7 paso 7e (rev7e-01): the collection and the selection - the attach decided before any NIF loads (SeleccionDeLaVista)
        Dim tablaDelAttach As DuenosDeSlot = Nothing
        Dim selectedCandidates = SeleccionDeLaVista(previewVariant, result, tablaDelAttach)

        ' Diagnostic toggles "Render armor" / "Render only armor" se aplican vía RenderHide en
        ' el draw loop (sin re-resolver candidates). Cada shape se categoriza a la salida del
        ' resolver y los handlers de los CheckBoxes setean RenderHide según categoría + estado
        ' de los toggles. Ver ApplyRenderToggleVisibility.

        ' pre-S7 paso 11 (F1-H4): the old rule of who receives the ARMA sculpt ([U] / [A] by slots, the global slot-33 source) is gone:
        ' the engine's law decides it per geometry (FO4_Base_Library.BipedScaleTargets, NpcMorphPoseResolver.PonerArreglosDeEscala) from
        ' the pieces below.
        For Each candidate In selectedCandidates
            LoadNifShapes(candidate, previewVariant.State, result)
        Next
        For Each efecto In ArtObjectsDeLasAdjuntas(result, tablaDelAttach).Concat(ArtObjectsDeLasHabilidades(previewVariant, result))
            Dim antes = result.Warnings.Count
            LoadNifShapes(efecto, previewVariant.State, result)
            Dim nifDelEfecto As Nifcontent_Class_Manolo = Nothing
            result.CandidateNif.TryGetValue(efecto, nifDelEfecto)
            Dim sinTrazar = If(nifDelEfecto Is Nothing, Nothing, ArtObjectLaw.HangsOf(nifDelEfecto).Untraced)
            If sinTrazar IsNot Nothing Then result.Warnings.AddOnce(ResolutionNotice.Warning($"{Path.GetFileName(efecto.DictKey)}: attach technique ""{sinTrazar}"" not supported; hung from the actor's root"))
            ' what is said of it goes with it («Render effects / art objects»)
            Dim marcar = True
#If DEBUG Then
            ' EstadoAbGate --render-effects [re-notices]'s directed mutant
            If NpcGateMutant.Activo("art-object-notice-unmarked") Then marcar = False
#End If
            If marcar Then
                For i = antes To result.Warnings.Count - 1 : result.Warnings(i) = result.Warnings(i).OfEffects() : Next
            End If
        Next
        PiezasDelBiped(state, selectedCandidates, tablaDelAttach, result)

        ' NOTA: Pipboy synthetic-skin pass se ejecuta DESPUÉS de PrepareSkeleton (no acá), porque
        ' necesita el SkeletonInstance del actor para descubrir el bone target via lookup
        ' case-insensitive contra el dictionary (evita hardcodear "PipboyBone" — distintas razas
        ' pueden tener otra convención de nombre). Ver llamada post-PrepareSkeleton más abajo.
        ' pre-S7 F1-H0 / paso 4: the Object Template's pieces (NPC_ and ARMO) hang by the actor's tree after PrepareSkeleton
        ' (NpcMountingResolver.ColgarPorElArbolDelActor): nothing of the mount is resolved here.

        Return result
    End Function

    ''' <summary>The art objects of what this collection put on (ArtObjectLaw; Fallout 4): one candidate per ARTO of an attached ARMA whose model loaded, in the order of the slot that loads it
    ''' (<paramref name="tabla"/>, the whole attach's); the ARMA the table leaves without its model - the skin under a garment - go last: a box that takes the garment off brings theirs back.</summary>
    Private Function ArtObjectsDeLasAdjuntas(result As MainForm.PreviewResolutionResult, tabla As DuenosDeSlot) As List(Of MainForm.MeshCandidate)
        Dim r As New List(Of MainForm.MeshCandidate)
        If result.AttachedCandidates.Count = 0 Then Return r
        Dim ranura = Function(c As MainForm.MeshCandidate) As Integer
                         Dim b = EntradaQueCargaElModelo(tabla, c.ArmorAddonFormID)
                         Return If(b < 0, Integer.MaxValue, b)
                     End Function
        Dim orden = result.AttachedCandidates.Max(Function(c) c.Order) + 1
        For Each e In ArtObjectLaw.EffectsOf(Of MainForm.MeshCandidate)(result.AttachedCandidates.OrderBy(ranura).Select(Function(c) (Owner:=c, ArtObject:=c.ArtObjectFormID)))
            Dim rec = _ctx.PluginManager.GetRecord(e.ArtObject)
            Dim arto = If(rec Is Nothing OrElse rec.Header.Signature <> "ARTO", Nothing, TryCast(Canon.CanonRecords.Arto(rec, _ctx.PluginManager), Canon.ArtoFO4))
            If arto Is Nothing OrElse String.IsNullOrEmpty(arto.ModelFileName) Then
                Dim idL = e.ArtObject
                Logger.LogLazy(Function() $"[ART-OBJECT] {idL:X8}: no ARTO record with a model")
                Continue For
            End If
            r.Add(New MainForm.MeshCandidate With {
                .Kind = MainForm.MeshCandidateKind.ArtObject, .DictKey = arto.ModelFileName, .SourceFormID = e.ArtObject, .ArtObjectFormID = e.ArtObject, .EffectOwners = e.Owners,
                .MaterialSwapFormID = arto.ModelMaterialSwap,
                .ColorRemapIndex = If(arto.ModelColorRemappingIndexPresente, CType(arto.ModelColorRemappingIndex, Single?), Nothing), .Order = orden})
            orden += 1
        Next
        Return r
    End Function

    ''' <summary>Skyrim SE: the art objects the actor's permanent abilities show (AbilityVisualsLaw), one for each effect - two of the same ARTO are two (0x1405DB1A0) -, hung after the biped's pieces (the
    ''' effects run once the actor has its 3D, 0x1405BCDE0). None in the views of a part of the actor.</summary>
    Private Function ArtObjectsDeLasHabilidades(previewVariant As MainForm.PreviewVariantDefinition, result As MainForm.PreviewResolutionResult) As List(Of MainForm.MeshCandidate)
        Dim r As New List(Of MainForm.MeshCandidate)
        If Not previewVariant.ShowsEffects Then Return r
        Dim orden = result.AttachedCandidates.Select(Function(c) c.Order).DefaultIfEmpty(-1).Max() + 1
        For Each v In previewVariant.State.AbilityVisuals.Where(Function(x) x.Shown AndAlso x.ArtObject <> 0UI)
            Dim arto = TryCast(Canon.CanonRecords.Arto(_ctx.PluginManager.GetRecord(v.ArtObject), _ctx.PluginManager), Canon.ArtoSSE)
            If arto Is Nothing OrElse String.IsNullOrEmpty(arto.ModelFileName) Then Continue For
            r.Add(New MainForm.MeshCandidate With {.Kind = MainForm.MeshCandidateKind.ArtObject, .DictKey = arto.ModelFileName, .SourceFormID = v.ArtObject, .ArtObjectFormID = v.ArtObject, .Order = orden})
            orden += 1
        Next
        Return r
    End Function

    ''' <summary>The editor IDs of the keywords of the race of <paramref name="state"/> (Nifcontent_Class_Manolo.RaceAttachKeywords).</summary>
    Private Function PalabrasClaveDe(state As MainForm.NPCVisualState) As List(Of String)
        Dim raza = RazaDe(state)
        If raza Is Nothing Then Return New List(Of String)
        Return raza.Keywords.Select(Function(k) _ctx.PluginManager.GetRecord(k.Keyword)?.EditorID).Where(Function(e) Not String.IsNullOrEmpty(e)).ToList()
    End Function

    ''' <summary>The skin's fast path: <paramref name="nuevo"/> in the place of <paramref name="viejo"/> among what the biped has on and among the owners of an art object.</summary>
    Friend Shared Sub CambiarAdjunto(result As MainForm.PreviewResolutionResult, viejo As MainForm.MeshCandidate, nuevo As MainForm.MeshCandidate)
        If viejo Is Nothing OrElse viejo Is nuevo Then Return
        nuevo.ModelWithoutShapes = viejo.ModelWithoutShapes
        For Each lista In result.CandidateNif.Keys.Select(Function(c) c.EffectOwners).Where(Function(l) l IsNot Nothing).Append(result.AttachedCandidates).ToList()
            Dim i = lista.IndexOf(viejo)
            If i >= 0 Then lista(i) = nuevo
        Next
    End Sub

    ''' <summary>pre-S7 paso 11 (F1-H4 unidad 2, el colector; respuesta_plan_q4_q5_q15.md § rv-113 «Que arma el colector»): THE PIECES OF THE
    ''' ACTOR'S BIPED for FO4_Base_Library.BipedScaleTargets, and each shape's piece (-1 = the head parts and all that is not a biped entry).
    ''' <list type="bullet">
    ''' <item>The worn ARMO in the inventory's order (state.LoadoutArmorFormIDs, without the ones another took off: result.WornGarments; the realization MainForm.PrendasParaRender builds: the CNTO
    ''' and then the outfit; an ARMO listed twice is one entry, "each new object at the end", FO4 0x14034F290 / 0x140504D80), each with ALL its
    ''' ARMA in the record's order (ArmoFO4.Models, [armo+0x2A8]: the declarant's walk 0x140651F26..F45 reads every addon, whatever its
    ''' race). One piece per drawn ARMA of the ARMO (its 3D, the candidate this collection loaded); an ARMO with none drawn still gives one
    ''' piece without 3D, for the declarant.</item>
    ''' <item>The skin's drawn ARMA (the body, the hands): biped entries too (the attach puts the skin first, 0x140506371 -&gt; 0x1403593D0)
    ''' but not an inventory item, so no addons (the declarant 0x140651E20 walks the inventory only).</item>
    ''' <item>OcupaElBiped: the ARMA kept at least one of the biped's slots in the attach's table (<paramref name="tabla"/>, the writer
    ''' 0x1403597E0 with ArmoAddonLaw.GanaLaRanura, P-RANURA): the biped entries the list 0x140661730 walks.</item>
    ''' </list>
    ''' Skyrim: nothing (no scale array).</summary>
    Private Sub PiezasDelBiped(state As MainForm.NPCVisualState, seleccion As List(Of MainForm.MeshCandidate), tabla As DuenosDeSlot,
                               result As MainForm.PreviewResolutionResult)
        If Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then Return
        Dim indice As New Dictionary(Of MainForm.MeshCandidate, Integer)(ReferenceEqualityComparer.Instance)
        Dim ocupa = Function(armaId As UInteger) As Boolean
                        If tabla Is Nothing OrElse armaId = 0UI Then Return False
                        For b = 0 To 31
                            If tabla.Dueno(b) IsNot Nothing AndAlso tabla.ArmaId(b) = armaId Then Return True
                        Next
                        Return False
                    End Function
        Dim agregar = Sub(c As MainForm.MeshCandidate, armo As Canon.ArmoFO4, addons As IReadOnlyList(Of Canon.ArmaFO4))
                          Dim arma3D = If(c Is Nothing, Nothing, TryCast(_ctx.GetParsedArma(c.ArmorAddonFormID), Canon.ArmaFO4))
                          If c IsNot Nothing Then indice(c) = result.PiezasDelBiped.Count
                          result.PiezasDelBiped.Add(New BipedScaleTargets.PiezaPuesta(armo, addons, arma3D, c IsNot Nothing AndAlso ocupa(c.ArmorAddonFormID)))
                      End Sub
        For Each c In seleccion
            If c.Kind = MainForm.MeshCandidateKind.Skin AndAlso c.ArmorAddonFormID <> 0UI Then
                agregar(c, TryCast(_ctx.GetParsedArmoEfectivo(c.SourceFormID), Canon.ArmoFO4), Array.Empty(Of Canon.ArmaFO4)())
            End If
        Next
        Dim vistos As New HashSet(Of UInteger)
        ' only what is WORN, seen or not (0x140651F05 -> 0x14034A9F0): a garment that another took off is in the inventory and declares no sculpt. One without slots has nobody to take it off
        Dim puestas = result.WornGarments.SelectMany(Function(p) p.Addons).Select(Function(c) c.SourceFormID).ToHashSet()
        For Each armoId In state.LoadoutArmorFormIDs
            If Not vistos.Add(armoId) Then Continue For
            Dim armo = TryCast(_ctx.GetParsedArmoEfectivo(armoId), Canon.ArmoFO4)
            If armo Is Nothing Then Continue For
            Dim sacada = armo.SlotMaskDe() <> 0UI AndAlso Not puestas.Contains(armoId)
#If DEBUG Then
            ' EstadoAbGate --vestir [worn-sculpt]'s directed mutant: the whole outfit, worn or not
            If NpcGateMutant.Activo("sculpt-of-what-is-not-worn") Then sacada = False
#End If
            If sacada Then Continue For
            Dim addons = armo.Models.Where(Function(m) m.ModelArmorAddon <> 0UI).
                Select(Function(m) TryCast(_ctx.GetParsedArma(m.ModelArmorAddon), Canon.ArmaFO4)).Where(Function(a) a IsNot Nothing).ToList()
            Dim dibujadas = seleccion.Where(Function(c) c.Kind = MainForm.MeshCandidateKind.Outfit AndAlso c.SourceFormID = armoId AndAlso c.ArmorAddonFormID <> 0UI).ToList()
            If dibujadas.Count = 0 Then
                agregar(Nothing, armo, addons)
            Else
                For Each c In dibujadas
                    agregar(c, armo, addons)
                Next
            End If
        Next
        For Each kv In result.ShapeCandidate
            Dim i As Integer
            result.ShapePieza(kv.Key) = If(indice.TryGetValue(kv.Value, i), i, -1)
        Next
    End Sub

    ''' <summary>pre-S7 paso 7e (rev7e-01): THE VIEW'S ATTACH, decided before any NIF loads - the collection (CollectMeshCandidates) and the
    ''' selection (SelectWinningCandidates: the outfit tournament, the writer's table over the whole attach, <paramref name="tablaDelAttach"/>,
    ''' and what that table decides of each ARMO's instance, InstanciasDelAttach). The first half of ResolvePreviewVariant, which loads the
    ''' NIFs of what it returns; it writes the race's head-part channels and the head parts' positions on <paramref name="result"/>.</summary>
    Private Function SeleccionDeLaVista(previewVariant As MainForm.PreviewVariantDefinition, result As MainForm.PreviewResolutionResult,
                                        ByRef tablaDelAttach As DuenosDeSlot) As List(Of MainForm.MeshCandidate)
        Dim state = previewVariant.State
        Dim sinColgar As New List(Of EquipResolver.EquipItem)
        Dim candidates = CollectMeshCandidates(state, result.Warnings, previewVariant.UseFaceGen, previewVariant.OnlyFaceCollect, previewVariant.OnlyOutfitCollect,
                                               previewVariant.RaceFilterBypassArmaFormID, result.InstanciaDelActor, sinColgar)
        HeadPartPositionsOf(state, candidates, result.HeadPartPositions)

        ' Engine-faithful, per-RACE head-part occlusion: RACE.DATA declares which worn biped slot hides each
        ' head-part channel (face-cull A, hair B, facial-hair C). Resolve the NPC's race once (cached parse;
        ' the same record is read ~20x/render) and turn it into slot-30-relative masks via RaceUtil. These
        ' drive both TapadoPorLoPuesto (which head parts to occlude/zap) and the render-time per-channel
        ' slice (HeadFaceCullMask / HeadHairSlotMask / HeadFacialHairMask, que NpcRenderHost combina con
        ' HeadPartChannelMask según el TIPO de cada head-part). Nothing race -> all masks 0 -> nothing
        ' occludes (safe under-hide), matching the old const's zero behaviour.
        Dim raceData As Canon.IRace = Nothing
        If state.RaceFormID <> 0UI Then
            Dim raceRec = _ctx.PluginManager.GetRecord(state.RaceFormID)
            If raceRec IsNot Nothing AndAlso raceRec.Header.Signature = "RACE" Then raceData = _ctx.ParseRaceCanonCached(raceRec)
        End If
        Dim faceCullMask As UInteger = RaceUtil.RaceFaceCullMask(raceData)
        Dim hairMask As UInteger = RaceUtil.RaceHairMask(raceData)
        Dim facialHairMask As UInteger = RaceUtil.RaceFacialHairMask(raceData)
        ' Los TRES canales crudos, por separado y sin unir: el render los combina por TIPO de head-part
        ' (HeadPartChannelMask), que es como los aplica el motor. SSE además reconstruye la máscara
        ' per-partición desde los BOD2 de los ítems ACTUALMENTE renderizados (attach 0x14021DAE0 fase 2).
        result.HeadFaceCullMask = faceCullMask
        result.HeadHairSlotMask = hairMask
        result.HeadHairFirstBit = RaceUtil.RaceHairFirstBit(raceData)
        result.HeadHairSecondBit = RaceUtil.RaceHairSecondBit(raceData)
        result.HeadFacialHairMask = facialHairMask
        ' Slot que ESTA raza reserva para el Pipboy (RACE.DATA 'Pipboy Biped Object').
        ' Es dato POR RAZA, no la constante 60 — el render lo consume para el
        ' strip coexist-by-design. 0 en Skyrim (el campo no existe en ese layout).
        result.PipboySlotMask = RaceUtil.RacePipboyMask(raceData)

        ' Per-segment worn-slot occlusion (Fase 2): the garments worn go with their own mask (WornGarments); ApplyRenderToggleVisibility
        ' recomputes the occlusion mask from the ones whose box is on (a render toggle hiding an item drops its slots).
        Return SelectWinningCandidates(candidates, sinColgar, result.Warnings, tablaDelAttach, result.WornGarments, adentro:=state IsNot Nothing AndAlso state.RazaQueSeVe <> 0UI)
    End Function

    ''' <summary>pre-S7 paso 7e (rev7e-01): SeleccionDeLaVista for the gates, without a render (EstadoAbGate --ranura and --hermanas-attach): the
    ''' selected candidates, no NIF loaded, and the writer's table over the whole attach.</summary>
    Friend Function AttachDeLaVista(previewVariant As MainForm.PreviewVariantDefinition) As (Seleccionados As List(Of MainForm.MeshCandidate), Tabla As DuenosDeSlot)
        Dim tabla As DuenosDeSlot = Nothing
        Dim sel = SeleccionDeLaVista(previewVariant, New MainForm.PreviewResolutionResult(), tabla)
        Return (sel, tabla)
    End Function

    Private Function CollectMeshCandidates(state As MainForm.NPCVisualState, warnings As List(Of ResolutionNotice), Optional useFaceGen As Boolean = False, Optional onlyFaceCollect As Boolean = False, Optional onlyOutfitCollect As Boolean = False,
                                           Optional raceFilterBypassArmaFormID As UInteger = 0UI,
                                           Optional ByRef instanciaSellada As ObjectTemplateResolver.CombinationResolution = Nothing,
                                           Optional sinColgar As List(Of EquipResolver.EquipItem) = Nothing) As List(Of MainForm.MeshCandidate)
        Dim candidates As New List(Of MainForm.MeshCandidate)
        Dim order As Integer = 0
        ' Collect scope (Full / OnlyFace / OnlyOutfit):
        '   • Skin (body) — Full only; OnlyFace and OnlyOutfit both drop it.
        '   • Outfit      — Full + OnlyOutfit (the picker's single-piece preview uses a 1-item draft);
        '                    OnlyFace drops it.
        '   • HeadParts + robot chunks — Full + OnlyFace; OnlyOutfit drops them.
        ' OnlyFaceCollect: editor host / MainForm "Only Face" ComboBox. OnlyOutfitCollect: the Edit Outfit
        ' picker's "selected piece only". Both funnel here via MainForm.PreviewVariantDefinition — no parallel paths.
        ' servoarmadura §2, Varham (a rule of the app the user approved, sv-10): inside the power armor, a base race whose own skin is a power armor
        ' piece does not put that skin (it is a frame already, and the worn frame is drawn); only that case, today Varham's PowerArmorRace
        Dim pielQueEsMarco = state.RazaQueSeVe <> 0UI AndAlso state.SkinFormID <> 0UI AndAlso EsDeServoarmadura(_ctx.GetParsedArmoEfectivo(state.SkinFormID))
        If Not onlyFaceCollect AndAlso Not onlyOutfitCollect AndAlso state.SkinFormID <> 0UI AndAlso Not pielQueEsMarco Then
            CollectArmoCandidates(state.SkinFormID, state, MainForm.MeshCandidateKind.Skin, candidates, order, warnings, raceFilterBypassArmaFormID)
        End If

        If Not onlyFaceCollect Then
            ' Use pre-resolved LoadoutArmorFormIDs (already expanded from LVLI).
            ' These are the final ARMO FormIDs for this specific variant.
            ' ⛔⛔ EL COLECTOR NO RESUELVE ATUENDOS: consume la realizacion que trae el estado, que arma
            ' `MainForm.PrendasParaRender` (borrador o sorteo de la OTFT, con su contexto de keywords).
            ' Aca vivia la SEGUNDA ley de la misma pregunta: leer la OTFT CRUDA y mandar sus prendas como si
            ' fueran ARMO. No expande listas por nivel, asi que con un atuendo de LVLI dibujaba CERO piezas
            ' --NPC desnudo-- y solo se notaba cuando la primera resolucion no tenia entrada. Una pregunta,
            ' una sede: si manana falta algo, falta en UN lugar y se arregla ahi.
            For Each armoFormID In state.LoadoutArmorFormIDs
                Dim desde = candidates.Count
                CollectArmoCandidates(armoFormID, state, MainForm.MeshCandidateKind.Outfit, candidates, order, warnings, raceFilterBypassArmaFormID)
                ' with nothing of its own on a biped slot it is worn all the same, at its turn (EquipResolver.PutOn)
                If sinColgar IsNot Nothing AndAlso Not candidates.Skip(desde).Any(Function(c) c.SlotMask <> 0UI) Then
                    sinColgar.Add(New EquipResolver.EquipItem With {.ArmoFormID = armoFormID, .Order = order, 
                                                                    .EquipMask = If(_ctx.GetParsedArmoEfectivo(armoFormID)?.SlotMaskDe(), 0UI), .DrawsNothing = True,
                                                                    .Tag = New List(Of MainForm.MeshCandidate)})
                    order += 1
                End If
                If state.PutOnByPieces.Contains(armoFormID) Then
                    Dim ranurasDeLaPiel = candidates.Where(Function(c) c.Kind = MainForm.MeshCandidateKind.Skin).Aggregate(0UI, Function(acc, c) acc Or c.ArmoOwnSlotMask)
                    For i = desde To candidates.Count - 1
                        candidates(i).PutOnByPiece = True
                        candidates(i).OverTheSkin = (candidates(i).ArmoOwnSlotMask And ranurasDeLaPiel) <> 0UI
                    Next
                End If
            Next
        End If

        ' HeadParts: Full + OnlyFace; OnlyOutfit (single-piece preview) drops them.
        If Not onlyOutfitCollect Then
            Dim mergedHeadParts = MergeHeadPartsWithRaceDefaults(state)
            CollectHeadPartCandidates(mergedHeadParts, New HashSet(Of UInteger)(), candidates, order, warnings, state, useFaceGen)
        End If

        ' Camino robot (NPC_.ObjectTemplate). Regla del motor: ObjectTemplateResolver elige UNA combinacion
        ' (kw-match -> primer Default -> primera); cada IncludedOmod con ModelPath es un chunk a montar por
        ' BSConnectPoint::Parents del skeleton del actor; los OMOD sin ModelPath pero con Properties alimentan
        ' OmodResolutionApplier con formType="NPC_". El AttachPoint se resuelve OMOD.DataAttachPoint -> KYWD
        ' -> EditorID, matcheado case-insensitive contra ConnectPointInfo.Name. Ver 24-robots-mounting.
        ' pre-S7 paso 7a, H-MSWP (rv-64): the actor's instance, ONCE per collection, at the place the NPC's combination was always built (the
        ' session's draw order, plan 6.0.2: lists, the NPC's combination, the worn ARMO - reading an election draws only a collection it does
        ' not name), and sealed on every piece of the actor's 3D collected so far - the skin, the worn ARMA and a worn ARMO's pieces, NOT
        ' the head parts (propuesta §2.10.13 «La cabeza FaceGen no la recibe») - and on the NPC's own pieces. The single piece (OnlyOutfit:
        ' the picker's preview of one garment, without an actor) goes as the file: none.
        Dim actorInstance = If(onlyOutfitCollect, Nothing, InstanciaDelActor(state, warnings))
        instanciaSellada = actorInstance
        If actorInstance IsNot Nothing Then
            For Each c In candidates
                If c.Kind <> MainForm.MeshCandidateKind.HeadPart Then c.ActorInstance = actorInstance
            Next
            CollectRobotChunkCandidates(state, actorInstance, candidates, order)
        End If

        Return candidates
    End Function

    ''' <summary>S5 F2.1 (A3): each drawn head part's POSITION in its list, by HDPT FormID, the input of its ActorAssembly.HeadPart (written by
    ''' NpcRenderHost.ApplyRenderToggleVisibility).
    ''' <list type="bullet">
    ''' <item>Skyrim SE: its position in HeadPartResolver.SseEngineHeadParts (the InitItem's expanded list, the one seat; P-S5-10 "List, no
    ''' notice": also with a FaceGen NIF installed). Since S5 F5.4 (D-S5-6) the view draws exactly that list (CollectHeadPartCandidates), so
    ''' every drawn head part has its position; the face's walk (0x140432BEF..C26) hangs nothing else.</item>
    ''' <item>Fallout 4: the collection's order (the host's order; RegistrationOrder.AssemblyRank gives every Fallout 4 piece (0, 0): P-2 names
    ''' SkyrimSE.exe's Load3D).</item>
    ''' </list></summary>
    Private Sub HeadPartPositionsOf(state As MainForm.NPCVisualState, candidates As List(Of MainForm.MeshCandidate), positions As Dictionary(Of UInteger, Integer))
        positions.Clear()
        Dim dibujados = candidates.Where(Function(c) c.Kind = MainForm.MeshCandidateKind.HeadPart AndAlso c.HeadPartHdptFormID <> 0UI).
                                   OrderBy(Function(c) c.Order).Select(Function(c) c.HeadPartHdptFormID).Distinct().ToList()
        If dibujados.Count = 0 Then Return
        ' the same test of the game as the list's law (HeadPartResolver.SessionIsSkyrimSe, S5 F5.4)
        If HeadPartResolver.SessionIsSkyrimSe() AndAlso state IsNot Nothing Then
            For Each e In HeadPartResolver.SseEngineHeadParts(state.RaceFormID, state.IsFemale, state.HeadPartFormIDs, _ctx.SedeDeHeadParts(),
                                                              AddressOf _ctx.ParseRaceCanonCached)
                positions(e.FormID) = e.Position
            Next
        End If
        For Each fid In dibujados
            If Not positions.ContainsKey(fid) Then positions(fid) = positions.Count
        Next
    End Sub

    ''' <summary>Thin instance wrapper over the shared <see cref="HeadPartResolver.MergeHeadPartsWithRaceDefaults"/>;
    ''' threads the head-part RESOLUTION SEAT through (<see cref="ResolucionDeHeadParts"/>, la misma
    ''' instancia que usa el bake) and unpacks the render-side state into the helper's primitive
    ''' parameter list. Real implementation + logging lives in the helper module.</summary>
    Friend Function MergeHeadPartsWithRaceDefaults(state As MainForm.NPCVisualState) As List(Of UInteger)
        If state Is Nothing Then Return New List(Of UInteger)
        Return HeadPartResolver.MergeHeadPartsWithRaceDefaults(state.RaceFormID, state.IsFemale, state.HeadPartFormIDs,
                                                               _ctx.SedeDeHeadParts(), AddressOf _ctx.ParseRaceCanonCached)
    End Function

    ''' <param name="raceFilterBypassArmaFormID">Preview-only: the ONE ARMA (the ARMA editor's "Only Model"
    ''' subject) that is collected even when the engine's per-ARMA race match rejects it. 0 = engine rule for
    ''' every ARMA. See <see cref="NpcRenderHost.RaceFilterBypassArmaFormID"/>.</param>
    Friend Sub CollectArmoCandidates(armoFormID As UInteger,
                                      state As MainForm.NPCVisualState,
                                      kind As MainForm.MeshCandidateKind,
                                      candidates As List(Of MainForm.MeshCandidate),
                                      ByRef order As Integer,
                                      warnings As List(Of ResolutionNotice),
                                      Optional raceFilterBypassArmaFormID As UInteger = 0UI,
                                      Optional actorInstance As ObjectTemplateResolver.CombinationResolution = Nothing)
        ' pre-S7 paso 7a (rv-64): <actorInstance> is the actor's instance sealed on every candidate of this ARMO (InstanciaDelActor; Nothing
        ' = none: the single piece, EmisionDeArmo's footprint, the Tools that ask the collector for one garment).
        ' EFECTIVA: la pregunta es que MALLAS va a emitir el motor. Con `TNAM` la lista de armatures
        ' sale del TERMINAL (SkyrimSE 0x14027E540 / Fallout4 0x140462410) y los `MODL` del hijo son
        ' letra muerta. Medido: 2 records del orden de carga cambian lo que se dibuja, en las DOS
        ' direcciones, y alcanzables solo en las razas que declaran esas ARMA.
        Dim armo = _ctx.GetParsedArmoEfectivo(armoFormID)
        If armo Is Nothing Then
            ' a garment that is not there is said by who resolved the outfit; the skin has nobody else to say it (user decision of 31-dec-2026)
            Dim avisa = kind = MainForm.MeshCandidateKind.Skin
#If DEBUG Then
            ' EstadoAbGate --notices [ntc-skin]'s directed mutant: an NPC without a body, and nothing says why
            If NpcGateMutant.Activo("missing-skin-untold") Then avisa = False
#End If
            If avisa AndAlso warnings IsNot Nothing Then warnings.AddOnce(ResolutionNotice.Fault($"Skin {armoFormID:X8} missing or not ARMO"))
            Return
        End If

        ' Head-occlusion slots THIS NPC's race actually declares (RACE.DATA A/B/C via RaceUtil), so an
        ' ARMO that occludes a head-part on a NON-standard biped slot (modded races — e.g. hair on 41)
        ' still contributes it to the head-part occupancy footprint below. Body/hand slots are excluded so
        ' this can NEVER re-mark body skin as covered (the exact regression the static HEADWEAR gate at
        ' .SlotMask below was added to prevent — "broke hands"). For vanilla FO4/SSE races
        ' RaceHeadOcclusionMask is a subset of HeadwearMaskForGame(), so this union is a byte-for-byte
        ' no-op (verified: vanilla FO4 A/B/C use only slots {30,31,32,48}). Engine parity: Fallout4.exe
        ' 0x14051F530 ORs the ARMO's full BOD2 and 0x140506460 tests it against the race's A/B/C fields —
        ' this restores that data-driven behaviour without the full-union skin-coverage regression.
        Dim raceHeadOcclSlots As UInteger = 0UI
        If state.RaceFormID <> 0UI Then
            Dim hdRaceRec = _ctx.PluginManager.GetRecord(state.RaceFormID)
            If hdRaceRec IsNot Nothing AndAlso hdRaceRec.Header.Signature = "RACE" Then
                raceHeadOcclSlots = RaceUtil.RaceHeadOcclusionMask(_ctx.ParseRaceCanonCached(hdRaceRec))
            End If
        End If
        Dim skinSlots As UInteger = BipedSlots.RegionMask(BipedSlots.BipedRegion.Body) Or BipedSlots.RegionMask(BipedSlots.BipedRegion.Hands)
        Dim headOcclGate As UInteger = BipedSlots.HeadwearMaskForGame() Or (raceHeadOcclSlots And (Not skinSlots))

        Dim useFaceGen As Boolean = RaceBuildsFaceGenHead(state)

        ' Servoarmadura §11.4: no power armor gate here any more (the game hangs the plates an outfit brings to a human; inside, the pieces come
        ' from LeyDeServoarmadura through VestirParaRender)
        Dim esServo = EsDeServoarmadura(armo)
#If DEBUG Then
        ' mutant pa-rechazo (CierreEnLoteNpcGate --pa sueltas, [pa-placas-sueltas]): the rejection of before (§11.4) - a power armor piece is not
        ' worn outside the power armor
        If esServo AndAlso state.RazaQueSeVe = 0UI AndAlso NpcGateMutant.Activo("pa-rechazo") Then Return
#End If
        ' NO early-out on ARMO.RaceFormID: vanilla convention is each ARMA declares its own
        ' race compatibility via RNAM + AdditionalRaces (MODL entries). An ARMO with
        ' RNAM=HumanRace is commonly worn by Ghouls/Synths if the sub-ARMAs list those as
        ' AdditionalRaces. The per-ARMA check (EquipResolver.ArmaMatchesRace) handles this correctly.
        ' Log the ARMO race only for visibility; don't reject based on it.


        ' Resolve OBTS/OMOD canonical view ONCE per ARMO. Shared by every MainForm.MeshCandidate
        ' produced for this ARMO's addons — they all live under the same combination overlay.
        ' The applier runs in ApplyShapeMaterialOverrides after the ARMA-direct base swap.
        ' OBTS sólo existe en Fallout 4: Nothing en Skyrim resuelve a un CombinationResolution vacío,
        ' mismo comportamiento que antes cuando el SSE ARMO_Data.Combinations venía siempre vacío.
        ' pre-S7 paso 6a (P-ROPA, rv-84): the combination the view ELECTED for this worn ARMO (MainForm.VestirParaRender,
        ' ObjectTemplateSelectorLaw), built from the published election with no draw. An ARMO without Object Template has none.
        ' THE SKIN WITHOUT AN INSTANCE (pre-S7 paso 7a, user decision of 9-dic, pre_s7\decisiones_usuario.md:144: «7a la borra junto con H-MSWP
        ' y [ot-piel-sin-instancia]»; propuesta §2.10.13 «La piel no lleva instancia»; pre_s7\rv30\piel_obts_para_propuesta.md §1-§5): the
        ' engine loads the skin - [npc+0x150], the Traits hoja's WNAM, else the race's [race+0x60] - with a NULL instance (FO4 0x1403593D0:
        ' 0x140359739 -> 0x140436B50 with r8 = 0, constructor 0x140436B65), so its Object Template runs on no path: no combination, no
        ' piece, no property. The only skin whose OBTS changed what is seen, SkinRadscorpionGlowing 1BC0E8, brings the swap its two hojas'
        ' own Object Template applies to the whole 3D (H-MSWP, MeshCandidate.ActorInstance; rv30\out\hmswp_medicion.txt:470, :476). The
        ' transition of 9-dic (the skin's OBTS through the seat with a null context and seed 1) is removed here.
        Dim omodResolution As ObjectTemplateResolver.CombinationResolution
        If kind = MainForm.MeshCandidateKind.Skin Then
#If DEBUG Then
            ' mutant piel-con-instancia (NpcModelMaterialGate [ot-piel-sin-instancia]): the transition of 9-dic back (the skin resolves its OBTS)
            Dim armoPiel = TryCast(armo, Canon.ArmoFO4)
            If NpcGateMutant.Activo("piel-con-instancia") AndAlso armoPiel?.Combinations IsNot Nothing AndAlso armoPiel.Combinations.Count > 0 Then
                omodResolution = ObjectTemplateSelectorLaw.ElegirYArmarArmo(armoPiel, ObjectTemplateSelectorLaw.Contexto.Nulo, 1UI, _ctx.PluginManager).Resolucion
            Else
                omodResolution = New ObjectTemplateResolver.CombinationResolution()
            End If
#Else
            omodResolution = New ObjectTemplateResolver.CombinationResolution()
#End If
        Else
            Dim eleccionArmo As ObjectTemplateSelectorLaw.Eleccion = Nothing
            state.EleccionesDeRopa.TryGetValue(armoFormID, eleccionArmo)
            If eleccionArmo Is Nothing Then
                ' THE GARMENT WITHOUT AN ELECTION (pre-S7 paso 6d; user decisions of 9-dic, pre_s7\decisiones_usuario.md:141, :143): an ARMO
                ' the view did not elect (OutfitPicker_Form's row through EmisionDeArmo, the Tools that ask the collector with a bare state)
                ' takes ONE combination, as every item that enters a container in the game (0x1402550F0 and its 5 callers, NULL context,
                ' re\paso6\prenda_sin_instancia\re.md): the session's store of NpcStateResolver elects it (the session's generator) and keeps
                ' it; the collector only reads it. A re-roll notice goes to the warnings (EmisionDeArmo hands them to the bar).
                Dim armoFo4 = TryCast(armo, Canon.ArmoFO4)
                Dim avisoPrenda As String = Nothing
                eleccionArmo = NpcStateResolver.EleccionDePrendaSinEleccion(armoFo4, _ctx.PluginManager, avisoPrenda)
                If avisoPrenda IsNot Nothing Then
                    Dim edid = _ctx.PluginManager.GetRecord(armoFormID)?.EditorID
                    warnings.AddOnce(ResolutionNotice.Info($"{If(String.IsNullOrEmpty(edid), armoFormID.ToString("X8"), edid)}: {avisoPrenda}").OfGarment(armoFormID))
                End If
                ' pre-S7 paso 7d (the coordinator's answer of 12-dic, rev7d-03): reading an election is a QUERY - it takes nothing from the
                ' session's generator (ObjectTemplateSelectorLaw.ResolucionDe: the election without a draw for what the election does not answer)
                omodResolution = ObjectTemplateSelectorLaw.ResolucionDeArmo(armoFo4, eleccionArmo, ObjectTemplateSelectorLaw.Contexto.Nulo, _ctx.PluginManager)
            Else
                Dim ctxArmo As ObjectTemplateSelectorLaw.Contexto = Nothing
                state.ContextoLlkcDeRopa.TryGetValue(armoFormID, ctxArmo)
                ' pre-S7 paso 7d (rev7d-03): the stored election, shown as it is (P6-2: the VIEW re-rolls when it dresses, not this query); with
                ' a context whose list is not the stored one, the election without a draw - never the session's generator
                omodResolution = ObjectTemplateSelectorLaw.ResolucionDeArmo(TryCast(armo, Canon.ArmoFO4), eleccionArmo,
                                                                            If(ctxArmo, ObjectTemplateSelectorLaw.Contexto.Nulo), _ctx.PluginManager)
#If DEBUG Then
                ' SocketsCacheGate C4 (the subject): the query draws again with the session's generator, as before rev7d-03 (the stored
                ' election re-anchored through the entry that draws, ObjectTemplateSelectorLaw.ResolverArmo, and its resolution)
                If NpcGateMutant.Activo("consulta-sortea") Then
                    Dim armoM = TryCast(armo, Canon.ArmoFO4)
                    Dim ctxM = If(ctxArmo, ObjectTemplateSelectorLaw.Contexto.Nulo)
                    Dim avisoM As String = Nothing
                    SyncLock NpcStateResolver.Generador.Bloque
                        Dim eM = ObjectTemplateSelectorLaw.ResolverArmo(armoM, ctxM, eleccionArmo, NpcStateResolver.Generador, _ctx.PluginManager, avisoM)
                        omodResolution = ObjectTemplateSelectorLaw.ResolucionDeArmo(armoM, eM, ctxM, _ctx.PluginManager)
                    End SyncLock
                End If
#End If
            End If
        End If

        ' The ARMO's Object Template pieces (OMOD with a model): one candidate each, formType "ARMO", sharing omodResolution with the
        ' candidates of its ARMA below - that shared resolution is how pre-S7 paso 4 finds the worn ARMA whose 3D they hang on
        ' (NpcMountingResolver.ColgarPorElArbolDelActor; FO4 0x14035F550 -> 0x140247F90). The ARMO's BOD2 makes a piece count as headwear
        ' for the toggle; the NPC_ path has no item and passes 0.
        CollectOmodChunkCandidates(omodResolution, armo.SlotMaskDe(), "ARMO", candidates, order, actorInstance, esServo, armoFormID)

        Dim addonOrder As List(Of UInteger)
        Dim armoFp As EquipResolver.ArmoFootprint
        Dim equipCtx = _ctx.EquipCtx(state.RaceFormID, state.IsFemale)
        If Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then
            ' Skyrim ARMO Armature = RArray PLANO de MODL (ARMA FormIDs), SIN INDX/Addon-Index
            ' (verificado: SkinNaked 0x00000D64 = 25×MODL, 0×INDX). TODOS los armatures aplican
            ' (torso/hands/feet + variantes por raza/bestia/niño); el filtro de raza (raceOk) de abajo
            ' elige los que matchean al NPC. El INDX-variant grouping de FO4 NO existe en Skyrim, y
            ' aplicarlo tomaba sólo el armature en posición 0 (el parser da índice posicional sin INDX)
            ' → una skin multi-armature perdía body/hands/feet = "sin manos"/"sin cuerpo".
            addonOrder = Canon.CanonInterpretacion.LeerComplementos(armo).Select(Function(a) a.ArmaFormID).ToList()
            armoFp = EquipResolver.BuildFootprint(armoFormID, equipCtx, addonOrder)
        Else
            ' pre-S7 paso 7d (P-ADDON, user decision of 4-dic: as the game; propuesta §2.10.13): WHICH ARMA THE ARMO LOADS, by the one seat
            ' ArmoAddonLaw - the request is the instance's AddonIndex (ArmoAddonLaw.PedidoAddon: the FNAM folded by the AddonIndex properties
            ' of omodResolution, the SAME resolution the material uses; the skin's is empty, so it asks the FNAM, 0x14035973E) and the groups
            ' are the rule of 0x1404629D0 over the models valid for the race (ArmoAddonLaw.GruposCargados: INDX 0 and the request, then the
            ' largest INDX not above it). ResolveEffectiveAddonIndex (the «Parent Combination Index» as AddonIndex, ADD from 0) and the
            ' «lowest INDX» fallback are gone. The models through the one reader of the layout (CanonInterpretacion.LeerComplementos).
            Dim armoFo4 = TryCast(armo, Canon.ArmoFO4)
            Dim fo4Models = If(armoFo4 IsNot Nothing, Canon.CanonInterpretacion.LeerComplementos(armoFo4), New List(Of ARMO_AddonEntry))
            ' every model's footprint: its race test (EquipResolver.ArmaMatchesRace with the Armor Race chain = 0x14045EF70) is the groups' input;
            ' the ARMA editor's «Only Model» bypass (NpcRenderHost.RaceFilterBypassArmaFormID) passes it, as below
            armoFp = EquipResolver.BuildFootprint(armoFormID, equipCtx, fo4Models.Select(Function(m) m.ArmaFormID).Distinct().ToList())
            Dim razaDe As New Dictionary(Of UInteger, Boolean)
            For Each af In armoFp.Addons
                razaDe(af.ArmaFormID) = af.RaceOk
            Next
            Dim razaOk = Function(a As UInteger) As Boolean
                             Dim ok As Boolean
                             Return (razaDe.TryGetValue(a, ok) AndAlso ok) OrElse (raceFilterBypassArmaFormID <> 0UI AndAlso a = raceFilterBypassArmaFormID)
                         End Function
            addonOrder = ArmoAddonLaw.GruposCargados(fo4Models, ArmoAddonLaw.PedidoAddon(armoFo4, omodResolution), razaOk)
        End If

        ' pre-S7 paso 7e (P-RANURA, user decision of 4-dic): the ARMA candidates of THIS ARMO, in the attach order (the groups' order,
        ' 0x14027EAE0 / 0x1404629D0 -> one writer pass each); which of them reach the list is the writer's, after the loop (SistersDelArmo).
        Dim hermanas As New List(Of MainForm.MeshCandidate)
        ' LEY ÚNICA: raza y footprint por armature salen de EquipResolver (FO4_Base_Library), acotado al
        ' grupo de Models que el AddonIndex efectivo seleccionó. Este bucle ya no decide slots: sólo resuelve
        ' lo suyo (malla, facebones, material swap, bone scale) para los armatures que la ley deja pasar.
        Dim addonFp As New Dictionary(Of UInteger, EquipResolver.ArmaFootprint)
        For Each af In armoFp.Addons
            addonFp(af.ArmaFormID) = af
        Next
        For Each armaFormID In addonOrder
            Dim arma = _ctx.GetParsedArma(armaFormID)
            If arma Is Nothing Then Continue For
            Dim fpArma As EquipResolver.ArmaFootprint = Nothing
            If Not addonFp.TryGetValue(armaFormID, fpArma) Then Continue For
            ' raceOk drives the skip below (app logic, always computed). The block under
            ' If Logger.Enabled is PURELY diagnostic — it dumps every ARMA at the effective addon
            ' index (even race-skipped ones) with its model flags (MO2F/MO3F/MO4F/MO5F) + all four
            ' model paths, so the bombín "human + robot" duplicate can be read off the log: which
            ' addons sit at this index, which races they accept, and whether a second ARMA is
            ' pulling in a 1st-person / facebones / robot-variant model.
            ' Engine rule, both games (RNAM + AdditionalRaces + the RACE.RNAM Armor-Race chain) — EXCEPT for the
            ' one ARMA the ARMA editor is previewing in "Only Model" scope, which is shown regardless of race so
            ' the user can see the mesh they're editing (see NpcRenderHost.RaceFilterBypassArmaFormID). No render
            ' path outside that editor scope passes a nonzero bypass.
            Dim raceOk As Boolean = fpArma.RaceOk _
                                    OrElse (raceFilterBypassArmaFormID <> 0UI AndAlso armaFormID = raceFilterBypassArmaFormID)
            If Logger.Enabled Then
                Dim a = arma
                Dim afid = armaFormID
                Dim armoFid = armoFormID
                Dim rOkL = raceOk
                Dim aFo4Log = TryCast(a, Canon.ArmaFO4)
                Dim maleFlagsLog As Byte = If(aFo4Log IsNot Nothing, aFo4Log.MaleFlags, CByte(0))
                Dim femaleFlagsLog As Byte = If(aFo4Log IsNot Nothing, aFo4Log.FemaleFlags, CByte(0))
                Dim maleFlags2Log As Byte = If(aFo4Log IsNot Nothing, aFo4Log.MaleFlags2, CByte(0))
                Dim femaleFlags2Log As Byte = If(aFo4Log IsNot Nothing, aFo4Log.FemaleFlags2, CByte(0))
                Dim maleSwapLog As UInteger = If(aFo4Log IsNot Nothing, aFo4Log.MaleMaterialSwap, 0UI)
                Dim femaleSwapLog As UInteger = If(aFo4Log IsNot Nothing, aFo4Log.FemaleMaterialSwap, 0UI)
                Dim maleRemapLog As Single? = If(aFo4Log IsNot Nothing AndAlso aFo4Log.MaleColorRemappingIndexPresente,
                                                 CType(aFo4Log.MaleColorRemappingIndex, Single?), Nothing)
                Logger.LogLazy(Function() $"[ARMA-MODELFLAGS] ARMO=0x{armoFid:X8} ARMA=0x{afid:X8} '{a.EditorID}' " &
                    $"race=0x{a.Race:X8} addRaces=[{String.Join(",", a.AdditionalRaces.Select(Function(x) x.Race.ToString("X8")))}] raceOk={rOkL} slot=0x{a.SlotMaskDe():X8} | " &
                    $"MO2F=0x{maleFlagsLog:X2}({NpcManagerFormat.DescribeModelFlags(maleFlagsLog)}) MO3F=0x{femaleFlagsLog:X2}({NpcManagerFormat.DescribeModelFlags(femaleFlagsLog)}) " &
                    $"MO4F=0x{maleFlags2Log:X2} MO5F=0x{femaleFlags2Log:X2} | " &
                    $"MO2S(matswap)=0x{maleSwapLog:X8} MO3S=0x{femaleSwapLog:X8} MO2C(remap)={If(maleRemapLog.HasValue, maleRemapLog.Value.ToString("F3"), "none")} | " &
                    $"MOD2='{a.MaleModelFilename}' MOD3='{a.FemaleModelFilename}' MOD4='{a.MaleModelFilename2}' MOD5='{a.FemaleModelFilename2}'")
            End If
            If Not raceOk Then
                Continue For
            End If

            ' pre-S7 paso 11 (F1-H4): the ARMA's sculpt is no longer stashed on the candidate (ArmaBoneScaleDeltas): the scale array reads it
            ' from the declarant's record (FO4_Base_Library.BipedScaleTargets.SculptDelSexo, the ARMA load's map of the sex).

            ' Resolve mesh path with ARMA-first / ARMO-WorldModel-fallback semantics.
            ' ARMO.MOD2 (male) / MOD4 (female) populate when the mesh is authored at ARMO level
            ' (robots: Assaultron skin has ARMO.MOD2=Assaultron.nif with empty ARMA.MOD2/MOD3).
            ' Humanoid armors inverse: ARMA has the mesh, ARMO.MOD2/MOD4 usually empty. Gender mirror
            ' inside each source: try same-gender first, then opposite.
            ' ⛔ La decisión vive en `EquipResolver.ResolverMalla`, UNA sola vez. Estaba escrita acá y
            ' otra vez en `BuildFootprint` con un criterio distinto —allá sólo miraba la ARMA—, así que
            ' el gate de oclusión del bake y el render discrepaban justo en el patrón de los robots.
            Dim malla = EquipResolver.ResolverMalla(arma, armo, state.IsFemale), meshPath = malla.Ruta
            If meshPath = "" Then
                Continue For
            End If

            Dim armaDictKey As String = NameUtils.NormalizeDictionaryKeyWithMeshesPrefix(meshPath)
            ' «Has FaceBones Model» (MO2F / MO3F bit 0, only in Fallout 4's ARMA): the game draws the plain model and its <model>_faceBones.nif is
            ' the INPUT of its vertices (AttachSkinnedObject 0x14035EA12..B02 -> HeadBakeService, FaceGenBuildPipeline.VerticesDeLaPrenda, which is
            ' not the law of the head parts). The flag is the CHOSEN model's: the slot keeps the model 0x14045F270 chose (a woman with no female
            ' path takes the male one, 0x14045F2F9..302; 0x140359B1B..23) and the test reads that model's flag (0x14035EA30..42); its _faceBones is of
            ' the same sex (0x14045F6C6..6D9). An ARMA without a path has none (0x14045F7B6..BF), so the ARMO's world model never has. Without the
            ' file the plain model stays as it is (0x14035EA76..79).
            Dim armaFaceBonesInputKey As String = ""
            If useFaceGen AndAlso NPC_Config.IsHeadBakeActive() AndAlso malla.Fuente = EquipResolver.FuenteDeMalla.Arma Then
                Dim armaFo4ForFlags = TryCast(arma, Canon.ArmaFO4)
                If armaFo4ForFlags IsNot Nothing AndAlso If(malla.Mujer, armaFo4ForFlags.FemaleFlagsHasFaceBonesModel, armaFo4ForFlags.MaleFlagsHasFaceBonesModel) Then
                    Dim fbKey = MeshPathHelpers.TryGetFaceBonesVariant(armaDictKey)
                    If fbKey <> "" Then
                        armaFaceBonesInputKey = fbKey
                        If Logger.Enabled Then
                            Dim afidLog = armaFormID, fbLog = fbKey
                            Logger.LogLazy(Function() $"[ARMA-FACEBONES] ARMA=0x{afidLog:X8} input (head-bake) dictKey='{fbLog}'")
                        End If
                    End If
                End If
            End If

            Dim effSlotMask As UInteger = fpArma.GeometryMask

            ' SlotMask = ARMA ∪ (ARMO ∩ región de cabeza). ⛔ NO es una máscara del motor: la oclusión de head
            ' parts usa el worn mask (BOD2 de los ARMO, `wornEquipMask`) y qué se DIBUJA sale de la tabla de
            ' dueños (EntradaQueCargaElModelo). Lo que queda leyendo esto es de la app: la categoría de display
            ' (ClassifyShapeCategory → «Render headwear»), la OcclusionMask de la UI de outfits y del bake, y
            ' la presencia en ShapeOwnSlots. ⛔ La nota vieja decía que el gate de cabeza evitaba «marcar la
            ' piel como cubierta (broke hands)»: esa ley (IsCoveredByOutfit) era inventada y ya no existe, y el
            ' "broke hands" era el motor — un ARMO que declara 34/35 desaloja NakedHands por el loop 1.
            ' The sister ARMA of this ARMO are all emitted; the writer decides them over the whole attach on the per-ARMA effSlotMask (pre-S7 paso 7e).
            ' MO2S/MO3S (material swap) y MO2C/MO3C (color remap) sólo existen en el ARMA de Fallout 4.
            Dim armaFo4ForSwap = TryCast(arma, Canon.ArmaFO4)
            Dim maleSwapC As UInteger = If(armaFo4ForSwap IsNot Nothing, armaFo4ForSwap.MaleMaterialSwap, 0UI)
            Dim femaleSwapC As UInteger = If(armaFo4ForSwap IsNot Nothing, armaFo4ForSwap.FemaleMaterialSwap, 0UI)
            Dim maleRemapC As Single? = If(armaFo4ForSwap IsNot Nothing AndAlso armaFo4ForSwap.MaleColorRemappingIndexPresente,
                                           CType(armaFo4ForSwap.MaleColorRemappingIndex, Single?), Nothing)
            Dim femaleRemapC As Single? = If(armaFo4ForSwap IsNot Nothing AndAlso armaFo4ForSwap.FemaleColorRemappingIndexPresente,
                                             CType(armaFo4ForSwap.FemaleColorRemappingIndex, Single?), Nothing)
            Dim armoSlotDe = armo.SlotMaskDe()
            ' Desempate del attach a igualdad de prioridad: ¿el ARMA declara NAM2 (lista de swap de textura
            ' de piel MASCULINA) y esa FLST tiene entradas? Ver MeshCandidate.ArmaTieneSwapDePielMasculina.
            ' El índice masculino es el del motor, no una elección de acá.
            Dim swapDePiel As Boolean = False
            If arma.MaleSkinTextureSwapListPresente AndAlso arma.MaleSkinTextureSwapList <> 0UI Then
                ' Por la SEDE y SIN guarda previa: la lista de swap de piel de un ARMA puede ser una FLST
                ' BORRADOR (decisión H del usuario), y el `GetRecord` que había acá antes la descartaba.
                Dim flst = _ctx.HeadParts.Flst(arma.MaleSkinTextureSwapList)
                swapDePiel = flst IsNot Nothing AndAlso flst.FormIDs IsNot Nothing AndAlso flst.FormIDs.Count > 0
            End If
            hermanas.Add(New MainForm.MeshCandidate With {
                .DictKey = armaDictKey,
                .FaceBonesDictKey = armaFaceBonesInputKey,
                .SlotMask = effSlotMask Or (armoSlotDe And headOcclGate),
                .ArmaOwnSlotMask = effSlotMask,
                .ArmoOwnSlotMask = armoSlotDe,
                .EsDeServoarmadura = esServo,
                .ArmoQueLoTrae = armoFormID,
                .ArmaTieneSwapDePielMasculina = swapDePiel,
                .Priority = ArmoAddonLaw.PrioridadDeRanura(arma, state.IsFemale),
                .PielQueEscribe = PielQueEscribe(arma, state.IsFemale, kind),
                .Kind = kind,
                .SourceFormID = armoFormID,
                .ArmorAddonFormID = armaFormID,
                .ArtObjectFormID = ArtObjectLaw.ArtObjectOf(arma),
                .TextureSetFormID = If(state.IsFemale,
                                       If(arma.FemaleSkinTexture <> 0UI, arma.FemaleSkinTexture, arma.MaleSkinTexture),
                                       If(arma.MaleSkinTexture <> 0UI, arma.MaleSkinTexture, arma.FemaleSkinTexture)),
                .MaterialSwapFormID = If(state.IsFemale,
                                          If(femaleSwapC <> 0UI, femaleSwapC, maleSwapC),
                                          If(maleSwapC <> 0UI, maleSwapC, femaleSwapC)),
                .ColorRemapIndex = If(state.IsFemale,
                                       If(femaleRemapC.HasValue, femaleRemapC, maleRemapC),
                                       If(maleRemapC.HasValue, maleRemapC, femaleRemapC)),
                .AlternateTextures = If(malla.Alternas Is Nothing, Nothing, AlternateTextureLaw.Read(malla.Alternas)),
                .OmodResolution = omodResolution,
                .ActorInstance = actorInstance,
                .Order = order
            })

        Next
        ' pre-S7 paso 7e (P-RANURA, rev7e-01): every sister ARMA of this ARMO is emitted, in the group's order (HermanasQueSeEmiten); who
        ' keeps each slot, which ARMA loads its model and where the ARMO's instance and pieces go is the writer's over the WHOLE attach
        ' (SelectWinningCandidates -> InstanciasDelAttach; the render's table, ApplyRenderToggleVisibility)
        For Each c In HermanasQueSeEmiten(hermanas, armoFormID)
            c.Order = order
            candidates.Add(c)
            ' [OUTFIT-RESOLVE] dump por cada candidate emitido. Tag PIPBOY-CANDIDATE cuando el SlotMask contiene bit 30 (slot 60 - Pipboy).
            Dim cL = c, kindL = kind, armoEdid = If(armo.EditorID, "")
            Dim tag = If((c.ArmaOwnSlotMask And BipedSlots.SlotBitPipboy) <> 0UI, "[OUTFIT-RESOLVE PIPBOY-CANDIDATE]", "[OUTFIT-RESOLVE]")
            Logger.LogLazy(Function() $"{tag} kind={kindL} order={cL.Order} ARMO=0x{armoFormID:X8} '{armoEdid}' ARMA=0x{cL.ArmorAddonFormID:X8} slot=0x{cL.ArmaOwnSlotMask:X8} mesh='{cL.DictKey}'")
            order += 1
        Next
    End Sub

    ''' <summary>pre-S7 paso 7e (P-RANURA, user decision of 4-dic: «gana la prioridad como el juego, 0x1403597E0»; propuesta §2.10.13 :607;
    ''' rev7e-01): WHICH SISTER ARMA OF AN ARMO REACH THE CANDIDATES - every one. The engine attaches every ARMA of the ARMO's group that
    ''' passes the race test, one writer pass each in the group's order (Fallout4.exe 0x1404629D0 -&gt; 0x14045F270 -&gt; 0x1403597E0; Skyrim
    ''' SE 0x14027EAE0 -&gt; 0x14027CD90 -&gt; 0x140218AE0), and the writer decides slot by slot who keeps it (ArmoAddonLaw.GanaLaRanura) and
    ''' which ARMA loads its model (the entry with the ARMO as parent, EntradaQueCargaElModelo) over the WHOLE attach: the skin first, then
    ''' every worn item. That decision has one seat, TablaDeDuenosPorSlot over the whole attach - the selection's (SelectWinningCandidates:
    ''' the instance's slot and the piece passes, InstanciasDelAttach) and the render's (ApplyRenderToggleVisibility: what is drawn) -, so
    ''' an ARMA the table leaves without its model is collected and not drawn, as every other ARMA of the attach.
    ''' <para>⛔ No prefilter over the sisters alone (the 7e r1 HermanasQueQuedan, rev7e-01): in Fallout 4 the writer's one-shot
    ''' (0x140359A90..B15) makes a sister's result depend on the items attached before it - the ARMO goes as parent to the FIRST slot the
    ''' ARMA wins that the ARMO declares, and an occupant with its ARMO as parent is compared without the «occupant wins by having more» test
    ''' (0x140359A2A / 0x140359A30) - so a sister that keeps no slot against its sisters alone can win one in the whole attach (the
    ''' reviewer's case: scripts\paso7e\sintetico_ranura_attach.json, EstadoAbGate --ranura [ranura-attach]).</para>
    ''' <para>Replaces «first addon claims the slot» (the first ARMA kept, a later overlapping one dropped whole: no citation of the engine),
    ''' which dropped the gloves of Armor_Raider_Suit_02B_GlovesC 0732B9 (prio 10) under the torso (prio 0) - rv30\out\ranura.txt.</para>
    ''' <para>Both games (Skyrim: user decision of 13-dic, «as the game»). Debug mutants: ranura-primera-gana, «first claims»
    ''' (NpcModelMaterialGate [ot-ranura], EstadoAbGate --ranura in Skyrim); hermanas-solas, the 7e r1 prefilter with its instance slots
    ''' (EstadoAbGate --ranura in Fallout 4, [ranura-attach]).</para></summary>
    Private Shared Function HermanasQueSeEmiten(hermanas As List(Of MainForm.MeshCandidate), armoFormID As UInteger) As List(Of MainForm.MeshCandidate)
#If DEBUG Then
        If NpcGateMutant.Activo("ranura-primera-gana") Then Return PrimeraGanaLaRanura(hermanas, armoFormID)
        If NpcGateMutant.Activo("hermanas-solas") Then Return HermanasSolas(hermanas, armoFormID)
#End If
        Return hermanas
    End Function

#If DEBUG Then
    ''' <summary>Mutant ranura-primera-gana (see HermanasQueSeEmiten): «first addon claims the slot», with the instance's slot without the
    ''' writer (the first slot the ARMA and its ARMO both cover).</summary>
    Private Shared Function PrimeraGanaLaRanura(hermanas As List(Of MainForm.MeshCandidate), armoFormID As UInteger) As List(Of MainForm.MeshCandidate)
        Dim quedan As New List(Of MainForm.MeshCandidate)
        ' «first addon claims the slot» (see the summary)
        Dim cubiertas As UInteger = 0UI
        For Each c In hermanas
            If c.ArmaOwnSlotMask <> 0UI AndAlso (c.ArmaOwnSlotMask And cubiertas) <> 0UI Then
                Dim cL = c
                Logger.LogLazy(Function() $"[ARMA-ARMATURE-DEDUP] ARMO=0x{armoFormID:X8} dropped ARMA=0x{cL.ArmorAddonFormID:X8} slot=0x{cL.ArmaOwnSlotMask:X8} (first addon claims the slot)")
                Continue For
            End If
            cubiertas = cubiertas Or c.ArmaOwnSlotMask
            ' the instance's slot without the writer: the first slot the ARMA and its ARMO both cover
            Dim comunes = c.ArmaOwnSlotMask And c.ArmoOwnSlotMask
            c.RanuraDeLaInstancia = If(comunes = 0UI, -1, System.Numerics.BitOperations.TrailingZeroCount(comunes))
            quedan.Add(c)
        Next
        Return quedan
    End Function

    ''' <summary>Mutant hermanas-solas (see HermanasQueSeEmiten): the 7e r1 prefilter - the writer over the sisters alone; a sister that keeps
    ''' no slot there is not emitted, the others take the instance's slot of that table.</summary>
    Private Shared Function HermanasSolas(hermanas As List(Of MainForm.MeshCandidate), armoFormID As UInteger) As List(Of MainForm.MeshCandidate)
        Dim quedan As New List(Of MainForm.MeshCandidate)
        Dim adjuntos As New List(Of AdjuntoDeBiped)
        For Each c In hermanas
            Dim a = AdjuntoDe(c)
            If a.HasValue Then adjuntos.Add(a.Value)
        Next
        Dim tabla = TablaDeDuenosPorSlot(adjuntos, Config_App.Current.Game)
        For Each c In hermanas
            If Not AdjuntoDe(c).HasValue OrElse tabla.ArmaId.Where(Function(x, b) tabla.Dueno(b) IsNot Nothing AndAlso x = c.ArmorAddonFormID).Any() Then
                ' Q7d-2: the slot where it takes the ARMO's instance, the writer's (EntradaQueCargaElModelo), -1 when it takes none
                c.RanuraDeLaInstancia = If(AdjuntoDe(c).HasValue, EntradaQueCargaElModelo(tabla, c.ArmorAddonFormID), -1)
                quedan.Add(c)
            Else
                Dim cL = c
                Logger.LogLazy(Function() $"[ARMA-RANURA] ARMO=0x{armoFormID:X8} ARMA=0x{cL.ArmorAddonFormID:X8} slot=0x{cL.ArmaOwnSlotMask:X8}: keeps no slot of the writer (0x1403597E0) against its sister ARMA - not attached")
            End If
        Next
        Return quedan
    End Function

    ''' <summary>The two mutants above decide the instance's slot in the collector, as the app they stand for did: InstanciasDelAttach keeps
    ''' it.</summary>
    Private Shared Function InstanciaDelColector() As Boolean
        Return NpcGateMutant.Activo("ranura-primera-gana") OrElse NpcGateMutant.Activo("hermanas-solas")
    End Function
#End If

    ''' <summary>pre-S7 paso 7e (rev7e-01; Q7d-2): what the WHOLE attach decides of each ARMO's instance, from the writer's table over it
    ''' (<paramref name="tabla"/>: TablaDeDuenosPorSlot over the skin and the worn items in the attach order, SelectWinningCandidates'):
    ''' <list type="bullet">
    ''' <item>every attached ARMA's MeshCandidate.RanuraDeLaInstancia: the entry its pass left with its ARMO as parent (EntradaDeLaInstancia),
    ''' -1 when it holds none (it took none, or a later pass took it: loop 1 0x140359982, loop 2 0x140359B17);</item>
    ''' <item>every worn ARMA's MeshCandidate.PielDeSuRanura: the skin texture a garment left in the slot its model hangs from;</item>
    ''' <item>(Fallout 4) the ARMO's pieces once per ARMA that holds its instance, with new clones each (Q7d-2, user decision of 12-dic;
    ''' re\paso4\re_armo_colgado.md §4 «Varios ARMA por ARMO»; 0x14035A6C2 -&gt; 0x14035F550 slot by slot). The first one's set the collector
    ''' emitted before the ARMA (CollectArmoCandidates); every further ARMA gets its own set here - fresh candidates (each loads its own NIF,
    ''' LoadNifShapes) added to <paramref name="destino"/>, named by PasadaDeArmaFormID. Skyrim has no Object Template.</item>
    ''' </list></summary>
    Private Sub InstanciasDelAttach(adjuntados As List(Of MainForm.MeshCandidate), tabla As DuenosDeSlot, destino As List(Of MainForm.MeshCandidate))
        For Each c In adjuntados
            Dim b = If(c.Kind = MainForm.MeshCandidateKind.Outfit, EntradaQueCargaElModelo(tabla, c.ArmorAddonFormID), -1)
            c.PielDeSuRanura = If(b < 0, 0UI, tabla.PielDePrenda(b))
        Next
        Dim delColector = False
#If DEBUG Then
        delColector = InstanciaDelColector()
#End If
        If Not delColector Then
            For Each c In adjuntados
                c.RanuraDeLaInstancia = If(AdjuntoDe(c).HasValue, EntradaDeLaInstancia(tabla, c.SourceFormID, c.ArmorAddonFormID), -1)
            Next
        End If
        If Config_App.Current.Game <> Config_App.Game_Enum.Fallout4 Then Return
        Dim order = If(destino.Count = 0, 0, destino.Max(Function(c) c.Order) + 1)
        For Each grupo In adjuntados.Where(Function(c) c.Kind <> MainForm.MeshCandidateKind.Attachment AndAlso c.OmodResolution IsNot Nothing AndAlso
                                                       c.RanuraDeLaInstancia >= 0).GroupBy(Function(c) c.OmodResolution)
            Dim instancias = grupo.OrderBy(Function(c) c.RanuraDeLaInstancia).ToList()
            Dim hasta = instancias.Count - 1
#If DEBUG Then
            ' the fixture's tooth (scripts\paso7e\sintetico_pasadas7e.json): the pieces hung once, on the first ARMA (the app before Q7d-2)
            If NpcGateMutant.Activo("pasada-unica") Then hasta = 0
#End If
            For i = 1 To hasta
                Dim a = instancias(i)
                Dim juego As New List(Of MainForm.MeshCandidate)
                CollectOmodChunkCandidates(a.OmodResolution, a.ArmoOwnSlotMask, "ARMO", juego, order, a.ActorInstance, a.EsDeServoarmadura, a.ArmoQueLoTrae)
                For Each p In juego
                    p.PasadaDeArmaFormID = a.ArmorAddonFormID
                    p.PutOnByPiece = a.PutOnByPiece
                    p.OverTheSkin = a.OverTheSkin
                    destino.Add(p)
                Next
            Next
        Next
    End Sub

    ''' <summary>The writer's entry of a candidate - ONE pass of the writer of the attach per ARMA of an attached ARMO (IdentidadDeAdjunto) -,
    ''' or Nothing when the writer does not touch it (not a skin or worn item, no ARMA, or an ARMA with no biped slot). The one conversion:
    ''' the selection's whole attach (SelectWinningCandidates), the outfit tournament and the gates.</summary>
    Friend Shared Function AdjuntoDe(c As MainForm.MeshCandidate) As AdjuntoDeBiped?
        If c Is Nothing OrElse Not EsAdjuntoDeBiped(c.Kind) Then Return Nothing
        If c.ArmaOwnSlotMask = 0UI OrElse c.ArmorAddonFormID = 0UI Then Return Nothing
        Return New AdjuntoDeBiped With {
            .Key = c.DictKey, .ArmaId = c.ArmorAddonFormID, .ArmoId = c.SourceFormID,
            .ArmaOwnSlots = c.ArmaOwnSlotMask, .ArmoOwnSlots = c.ArmoOwnSlotMask,
            .TieneSwapDePiel = c.ArmaTieneSwapDePielMasculina, .Priority = c.Priority, .Piel = c.PielQueEscribe}
    End Function

    ''' <summary>The skin texture a worn ARMA writes in its slots (ArmoAddonLaw.PielDeRanura), 0 when its TXST does not exist (the engine's form is then null and writes nothing) and for the actor's
    ''' own skin (MeshCandidate.PielQueEscribe).</summary>
    Private Function PielQueEscribe(arma As Canon.IArma, esMujer As Boolean, kind As MainForm.MeshCandidateKind) As UInteger
        If kind <> MainForm.MeshCandidateKind.Outfit Then Return 0UI
#If DEBUG Then
        ' NpcModelMaterialGate --garment-skin directed mutant: the app before 20-dec (a garment's own skin texture is never read)
        If NpcGateMutant.Activo("garment-skin-ignored") Then Return 0UI
#End If
        Dim fid = ArmoAddonLaw.PielDeRanura(arma, esMujer)
        Return If(fid <> 0UI AndAlso _ctx.HeadParts.Txst(fid) IsNot Nothing, fid, 0UI)
    End Function

    ''' <summary>Qué emite REALMENTE un ARMO sobre este NPC, contestado por el MISMO código que arma el
    ''' render: se corre <see cref="CollectArmoCandidates"/> sobre listas frescas y se mira qué salió.
    ''' <para>⛔ Son DOS preguntas distintas, y el selector de atuendos contestaba las dos con una sola
    ''' respuesta —«¿tiene armature de esta raza?»— que no es ninguna de las dos:</para>
    ''' <list type="bullet">
    ''' <item><b>Dibuja</b> = emitió ALGÚN candidate. Incluye el carril de chunk-mount de OMOD, que sale
    ''' ANTES de mirar los armatures y se dibuja por la pasada slotless de la resolución de slots. Un ARMO
    ''' que sólo monta por socket se ve perfecto y no tiene un solo armature: por eso
    ''' <c>ArmoFootprint.DibujaAlgunArmature</c> —que sólo mira armatures— es un SUBCONJUNTO de esto y
    ''' sirve para AFIRMAR, nunca para DESCARTAR.</item>
    ''' <item><b>Compite</b> = emitió algún candidate no-Skin con <c>SlotMask &lt;&gt; 0</c>. Es LITERALMENTE
    ''' el filtro con el que el render arma su torneo (<c>slottedCandidates</c>, en
    ''' <c>ApplyEquipSlotResolution</c>): un ARMO que no aporta ninguno no cuelga nada en un slot. Igual se pone, con su
    ''' BOD2, y saca a las que pisa (<c>EquipItem.DrawsNothing</c>, EquipResolver.PutOn). Los chunk-mounts salen con <c>SlotMask = 0</c>.</item>
    ''' </list>
    ''' <para>Vive acá, al lado de la ley, y no en el formulario que la necesita: reconstruirla afuera sería
    ''' otra copia del colector, que es lo que <c>ResolverMalla</c> vino a terminar. Es de sólo lectura sobre
    ''' <paramref name="state"/> —las tres listas son del llamador— y corre en el hilo de UI igual que
    ''' <c>NpcSkinLivePreview.ResolveBodySkinCandidates</c>, que ya la llama así desde un diálogo.</para>
    ''' <para><b>El contexto OBTS se puede PEDIR</b> con <paramref name="ctx"/> (pre-S7 paso 7d, rv-66: los pares (palabra, chance) del
    ''' camino de LVLI, <see cref="CaminoDeLvli.Contexto"/>; el estado lo lee de <c>ContextoLlkcDeRopa</c>): el MISMO contexto que
    ''' <c>MainForm.ProyeccionesDelBorrador</c> publica al preview por el camino de cada pick, así que la fila resuelve la combinación
    ''' y el AddonIndex (ArmoAddonLaw.PedidoAddon) que el dibujo.</para>
    '''
    ''' <para>⛔ <b>El estado COMPARTIDO no se toca.</b> Cuando el contexto pedido difiere del que el estado ya trae, se trabaja sobre un
    ''' CLON — el hilo de UI pregunta mientras los renders de fondo leen el mismo estado. Y no hay una segunda ley del contexto: todos lo
    ''' leen de <c>state.ContextoLlkcDeRopa</c>; el llamador sólo aporta un estado que describe el loadout que está armando.</para>
    '''
    ''' <para>Una pieza ARMO <b>directa</b> no pasó por ningún LLKC: su contexto es el nulo (0x140508776..799), como la piel del WNAM.</para>
    ''' <para>⛔ Y devuelve TAMBIÉN LAS DOS MÁSCARAS del torneo, porque son la MISMA respuesta y ya
    ''' estaban calculadas acá adentro. El selector de atuendos las derivaba por su cuenta con
    ''' <c>EquipResolver.BuildFootprint(addonFormIDs:=Nothing)</c> —la unión de TODOS los Models— mientras
    ''' el render las arma con los candidates que EMITIÓ: el grupo INDX que resolvió OBTS y ya pasado por
    ''' todas las ARMA hermanas que pasan la raza (<c>HermanasQueSeEmiten</c>, pre-S7 paso 7e, rev7e-01; antes el dedup «first claims»). Medido sobre FO4
    ''' (con el dedup viejo): 10 de 1.067 ARMO donde ese filtro pierde bits de la unión, así que la fila podía decir «✗ eliminated» sobre una
    ''' prenda que el render dibuja. Se agregan con las MISMAS expresiones del torneo
    ''' (ver <c>armoGroups</c>/<c>equipItems</c> más abajo en este archivo) y sobre el MISMO filtro: el
    ''' grupo de un ARMO son sus candidates no-Skin con <c>SlotMask &lt;&gt; 0</c>. Una segunda derivación
    ''' es una segunda ley, y ésta ya divergía.</para>
    ''' <para>Sin candidates que compitan va en 0 la de oclusión; la de equipar es siempre la del ARMO: puesto
    ''' sin colgar nada, saca a las que pisa (EquipResolver.PutOn).</para></summary>
    Friend Function EmisionDeArmo(armoFormID As UInteger,
                                  state As MainForm.NPCVisualState,
                                  Optional ctx As ObjectTemplateSelectorLaw.Contexto = Nothing,
                                  Optional avisos As List(Of ResolutionNotice) = Nothing) _
                                  As (Dibuja As Boolean, Compite As Boolean, EquipMask As UInteger, OcclusionMask As UInteger)
        If armoFormID = 0UI OrElse state Is Nothing Then Return (False, False, 0UI, 0UI)
#If DEBUG Then
        ' pre-S7 paso 7d (rev7d-03): SocketsCacheGate C4 / OutfitDraftSaveGate C35 P4 - the row's context ignored, the emission resolved with
        ' the state's (the defect C35 was written for)
        If NpcGateMutant.Activo("emision-sin-contexto") Then ctx = Nothing
#End If
        ' Sólo se clona cuando el contexto pedido DIFIERE del que el estado ya dice para este ARMO: con
        ' `Nothing` -o con el mismo- corre byte a byte como antes y no paga nada. Es exacto, no una
        ' heurística: se comparan los conjuntos.
        If ctx IsNot Nothing AndAlso Not MismoContextoDe(state, armoFormID, ctx) Then
            state = ConEsteContexto(state, armoFormID, ctx)
        End If
        Dim candidates As New List(Of MainForm.MeshCandidate)
        Dim order As Integer = 0
        ' pre-S7 paso 6d: the collector's notices for this ARMO (the re-roll of its stored election, NpcStateResolver) go to the caller's
        ' list when it passes one (MainForm.EmisionDeArmo hands them to the bar)
        Dim warnings = If(avisos, New List(Of ResolutionNotice))
        CollectArmoCandidates(armoFormID, state, MainForm.MeshCandidateKind.Outfit, candidates, order, warnings)
        ' El grupo del ARMO, con el MISMO filtro que `slottedCandidates` del torneo.
        ' ⛔ EN UNA SOLA LINEA a proposito: el caso C16 del gate compara ESTE predicado contra el del
        ' render linea por linea, para que las dos leyes no se puedan separar. Partido en dos, el
        ' comparador ve medio predicado y da ROJO por la FORMA en que esta escrito.
        Dim grupo = candidates.Where(Function(c) c.Kind <> MainForm.MeshCandidateKind.Skin AndAlso c.SlotMask <> 0UI).ToList()
        Return (Dibuja:=candidates.Count > 0,
                Compite:=grupo.Count > 0,
                EquipMask:=If(grupo.Count > 0, grupo(0).ArmoOwnSlotMask, If(_ctx.GetParsedArmoEfectivo(armoFormID)?.SlotMaskDe(), 0UI)),
                OcclusionMask:=grupo.Aggregate(0UI, Function(acc, c) acc Or c.SlotMask))
    End Function

    ''' <summary>¿El estado YA dice exactamente ese contexto para este ARMO (<c>ContextoLlkcDeRopa</c>)? pre-S7 paso 7d (rv-66): el
    ''' contexto es el del selector - el nivel, la marca épica y los pares (palabra, chance), una entrada por palabra (0x140316D28..38: gana
    ''' la de más afuera), comparados como conjunto -, y lo nulo (sin camino) es una entrada ausente.</summary>
    Private Shared Function MismoContextoDe(state As MainForm.NPCVisualState, armoFormID As UInteger,
                                            ctx As ObjectTemplateSelectorLaw.Contexto) As Boolean
        Dim actual As ObjectTemplateSelectorLaw.Contexto = Nothing
        state.ContextoLlkcDeRopa.TryGetValue(armoFormID, actual)
        If actual Is Nothing Then Return ctx.EsNulo
        Return actual.EsNulo = ctx.EsNulo AndAlso actual.Nivel = ctx.Nivel AndAlso actual.Epica = ctx.Epica AndAlso
               actual.Entradas.OrderBy(Function(e) e.Palabra).SequenceEqual(ctx.Entradas.OrderBy(Function(e) e.Palabra))
    End Function

    ''' <summary>Un estado IGUAL al de entrada salvo por el contexto del selector de UN ARMO. El original no se toca: se REEMPLAZA la
    ''' instancia del diccionario en el clon (la garantía es de acá y no de que <c>CloneVisualState</c> copie en profundidad); el
    ''' contexto es inmutable.</summary>
    Private Function ConEsteContexto(state As MainForm.NPCVisualState, armoFormID As UInteger,
                                     ctx As ObjectTemplateSelectorLaw.Contexto) As MainForm.NPCVisualState
        Dim clon = _stateResolver.CloneVisualState(state)
        Dim propio As New Dictionary(Of UInteger, ObjectTemplateSelectorLaw.Contexto)(clon.ContextoLlkcDeRopa)
        If ctx.EsNulo Then propio.Remove(armoFormID) Else propio(armoFormID) = ctx
        clon.ContextoLlkcDeRopa = propio
        Return clon
    End Function

    ''' <summary>pre-S7 paso 7a, H-MSWP (propuesta_pre_s7.md §2.10.13 «Qué cambia en la app» 3; rv-64): THE ACTOR'S INSTANCE - the
    ''' CombinationResolution of the NPC's Object Template by the combination the resolution ELECTED (NPCVisualState.ObjectTemplateEleccion,
    ''' pre-S7 paso 6a; ObjectTemplateSelectorLaw.ResolucionDeNpc, built from the published election with no draw). In the game it is the
    ''' NPC's instance (extra 0xBA): 0x1402474C0 writes the combination's index and its includes into extra 0x35, 0x14027EEB0 -&gt;
    ''' 0x14024A680 -&gt; 0x140457420 creates it (vfunc +0x2B0, 0x140652E90) and 0x14064E010 -&gt; 0x140662330 applies its properties
    ''' (pre_s7\rv30\hmswp_para_propuesta.md §1.1). ONE owner for the full render and the skin's fast path
    ''' (NpcSkinLivePreview.ResolveBodySkinCandidates calls it with the host's LastRenderedState): both build it from the same election.
    ''' Nothing when the actor has no Object Template. A state with combinations and no election (one built by hand) is not elected here - the
    ''' collector only reads -: an empty instance, and the warning says why (avance.md «Paso 6» §3n).</summary>
    Friend Function InstanciaDelActor(state As MainForm.NPCVisualState, warnings As List(Of ResolutionNotice)) As ObjectTemplateResolver.CombinationResolution
        If state Is Nothing OrElse Not state.HasObjectTemplate OrElse state.ObjectTemplateCombinations Is Nothing OrElse
           state.ObjectTemplateCombinations.Count = 0 Then Return Nothing
        ' [DIAG] Entry log - GATEADO POR Logger.Enabled: `apSlotStr` resuelve un KYWD (GetRecord + parse del EditorID) POR CADA
        ' attach-point del NPC; eso se pagaba entero en release, donde el log ni existe.
        If Logger.Enabled Then
            Dim stateFid = state.FormID
            Dim stateRace = state.RaceFormID
            Dim otCount = state.ObjectTemplateCombinations.Count
            Dim apSlotCount = If(state.AttachParentSlotFormIDs Is Nothing, 0, state.AttachParentSlotFormIDs.Count)
            Dim apSlotStr = If(state.AttachParentSlotFormIDs Is Nothing OrElse state.AttachParentSlotFormIDs.Count = 0, "[]",
                               "[" & String.Join(",", state.AttachParentSlotFormIDs.Select(Function(f) "0x" & f.ToString("X8") & "(" & ObjectTemplateResolver.KywdEditorIdSafe(f, _ctx.PluginManager) & ")")) & "]")
            Logger.LogLazy(Function() $"[ACTOR-INSTANCE] npc=0x{stateFid:X8} race=0x{stateRace:X8} combos={otCount} npcAPPR={apSlotCount}={apSlotStr}")
        End If
        If state.ObjectTemplateEleccion Is Nothing Then
            If warnings IsNot Nothing Then warnings.AddOnce(ResolutionNotice.Fault($"{state.FormID:X8}: no combination of its pieces was chosen; not drawn."))
            Return New ObjectTemplateResolver.CombinationResolution()
        End If
        ' pre-S7 paso 7d (rev7d-03): reading the published election is a QUERY: nothing from the session's generator
        Return ObjectTemplateSelectorLaw.ResolucionDeNpc(state.ObjectTemplateCombinations, state.AttachParentSlotFormIDs, state.RaceFormID,
                                                         state.ObjectTemplateEleccion, state.ObjectTemplateContexto, _ctx.PluginManager)
    End Function

    ''' <summary>The NPC's Object Template pieces (NPC_.OBTE): one candidate per included OMOD with a model of the actor's instance
    ''' (CollectOmodChunkCandidates); the pieces hang by the actor's tree (NpcMountingResolver.ColgarPorElArbolDelActor, pre-S7 F1-H0). Since
    ''' 7a the instance's properties reach them - and the rest of the actor's 3D - by MeshCandidate.ActorInstance (the reference's pass),
    ''' not as the piece's own resolution. The skeleton merge is PrepareSkeleton's (BPTD.MODL by RACE.GNAM).</summary>
    Private Sub CollectRobotChunkCandidates(state As MainForm.NPCVisualState,
                                            actorInstance As ObjectTemplateResolver.CombinationResolution,
                                            candidates As List(Of MainForm.MeshCandidate),
                                            ByRef order As Integer)
        ' Chunks de robot y de criatura: salen del record del NPC, no de un ARMO, así que no hay slots
        ' que heredar. Es lo que deja los CUERNOS DE BRAHMIN fuera del toggle de headwear.
        CollectOmodChunkCandidates(actorInstance, 0UI, "NPC_", candidates, order, actorInstance)
    End Sub

    ''' <summary>The Object Template's pieces of a CombinationResolution (ObjectTemplateSelectorLaw.ResolucionDeNpc / ResolucionDeArmo): one
    ''' Attachment candidate per included OMOD with a model, in the list's order (the engine clones and hangs them in that order, FO4
    ''' 0x140434C70 / 0x140434F60), with its Attach Point Index (the include's byte +8, 0x140251D90). <paramref name="formType"/> marks the
    ''' origin ("NPC_" robot, "ARMO" worn item) for the tree's passes. A worn ARMO's pieces carry its resolution as their own instance
    ''' (OmodResolution: the piece's pass, and how pre-S7 paso 4 finds the worn ARMA they hang on); the NPC's pieces carry none of their own
    ''' (pre-S7 paso 7a: the NPC's instance is the ACTOR's, <paramref name="actorInstance"/>, applied by the reference's pass to the whole 3D).
    ''' Nothing of the mount is resolved here: the actor's tree hangs them (NpcMountingResolver.ColgarPorElArbolDelActor).</summary>
    ''' <param name="ownerSlotMask">BOD2 del ítem del que cuelgan estos chunks, o 0 cuando no hay ítem
    ''' con slots (camino <c>NPC_</c>: robots y criaturas). Viaja al candidato como
    ''' <see cref="MainForm.MeshCandidate.MountOwnerSlotMask"/> y lo consume SÓLO la categoría de display.</param>
    Private Sub CollectOmodChunkCandidates(resolution As ObjectTemplateResolver.CombinationResolution,
                                           ownerSlotMask As UInteger,
                                           formType As String,
                                           candidates As List(Of MainForm.MeshCandidate),
                                           ByRef order As Integer,
                                           actorInstance As ObjectTemplateResolver.CombinationResolution,
                                           Optional delDeServoarmadura As Boolean = False,
                                           Optional armoQueLoTrae As UInteger = 0UI)
        Dim delActor = String.Equals(formType, "NPC_", StringComparison.Ordinal)
        Dim propia = If(delActor, Nothing, resolution)
        ' the piece's own paint: the swap (MODS) and the index (MODC) of its OMOD's model, put on when the piece is hung (0x140434FC0..C7 -> 0x140255E00), before the actor's instance. A worn ARMO's
        ' piece takes its own in the game too, and none installed has any: not carried here (decision of the user of 29-dec: the robots')
        Dim conPintura = delActor
#If DEBUG Then
        ' EstadoAbGate --pieces [own-paint]'s directed mutant: the piece as its file, the app before
        If NpcGateMutant.Activo("piece-no-own-paint") Then conPintura = False
#End If
        For i = 0 To resolution.IncludedOmods.Count - 1
            Dim omod = resolution.IncludedOmods(i)
            If omod Is Nothing OrElse String.IsNullOrEmpty(omod.ModelFileName) Then Continue For ' property-only OMODs
            ' Note: vanilla rusty/variant OMODs (Bot_ArmLeftProtectronRusty1 etc.) have FormType=NONE while the originals have
            ' FormType=NPC_. Filtering by FormType would drop the variants - they render in-game, so any FormType is accepted here.
            Dim apIdx = If(i < resolution.IncludedOmodApIdx.Count, resolution.IncludedOmodApIdx(i), CByte(0))
            candidates.Add(New MainForm.MeshCandidate With {
                .DictKey = NameUtils.NormalizeDictionaryKeyWithMeshesPrefix(omod.ModelFileName),
                .SlotMask = 0UI,
                .Priority = 0,
                .Kind = MainForm.MeshCandidateKind.Attachment,
                .EsDeServoarmadura = delDeServoarmadura,
                .ArmoQueLoTrae = armoQueLoTrae,
                .SourceFormID = omod.FormID,
                .ChunkOmodFormID = omod.FormID,
                .MaterialSwapFormID = If(conPintura, omod.ModelMaterialSwap, 0UI),
                .ColorRemapIndex = If(conPintura AndAlso omod.ModelColorRemappingIndexPresente, CType(omod.ModelColorRemappingIndex, Single?), Nothing),
                .MountOwnerSlotMask = ownerSlotMask,
                .MountApIdx = apIdx,
                .OmodResolution = propia,
                .OmodResolutionFormType = formType,
                .ActorInstance = actorInstance,
                .Order = order
            })
            order += 1
        Next
    End Sub

    Private Sub CollectHeadPartCandidates(headPartFormIDs As IEnumerable(Of UInteger),
                                          visited As HashSet(Of UInteger),
                                          candidates As List(Of MainForm.MeshCandidate),
                                          ByRef order As Integer,
                                          warnings As List(Of ResolutionNotice),
                                          state As MainForm.NPCVisualState,
                                          Optional useFaceGen As Boolean = False)
        ' THE race gate, engine-faithful: RACE.DATA bit 0x2 "FaceGen Head" (see RaceBuildsFaceGenHead).
        ' A race without it builds no facegen head at all, so none of its head parts render — this is what
        ' keeps human teeth/mouths off dogs, robots and creatures even when a buggy NPC.PNAM lists one
        ' (e.g. EncRaiderDog01 → MaleMouthHumanoidDirtyTeethMissing).
        ' It replaces the old "does the RACE declare any head parts?" proxy AND the per-HDPT RNAM check
        ' (see CollectHeadPartCandidate): the engine applies neither of those when assembling a worn head.
        If Not RaceBuildsFaceGenHead(state) Then
            Logger.LogLazy(Function() $"[HEADPART] race 0x{If(state Is Nothing, 0UI, state.RaceFormID):X8} has no RACE.DATA FaceGen-Head flag — no head parts rendered (the engine builds no facegen head for it).")
            Return
        End If

        ' S5 F5.4 (D-S5-6): Skyrim SE walks the entries of THE list (EnumerateHdptChain over the roots MergeHeadPartsWithRaceDefaults gave =
        ' HeadPartResolver.SseEngineHeadParts): each part once, in the list's order, with its effective type (HeadPartResolver's colour
        ' rule over the list) and whether an HNAM brought it, without expanding the HNAM again (an extra of a unique type already taken is
        ' not in the list). Fallout 4 keeps its walk below.
        If HeadPartResolver.SessionIsSkyrimSe() Then
            For Each e In HeadPartResolver.EnumerateHdptChain(headPartFormIDs, _ctx.SedeDeHeadParts())
                If Not visited.Add(e.Fid) Then Continue For
                AddHeadPartCandidate(e.Hdpt, e.Fid, e.EffectivePartType, e.Parent <> 0UI, candidates, order, state, useFaceGen)
            Next
            Return
        End If

        ' Pre-compute Misc->parent effective-type promotion for the top-level (parent=-1) case:
        ' vanilla NPC.PNAM often lists a hairline both in the hair's HNAM and standalone in PNAM;
        ' without this map the cascade depended on visit order. Shared helper = single source of
        ' truth with the bake's EnumerateHdptChain (no duplicated rule).
        Dim miscToParentEffective = HeadPartResolver.BuildMiscToParentEffective(headPartFormIDs, _ctx.SedeDeHeadParts())

        For Each hdptFormID In headPartFormIDs.Where(Function(id) id <> 0UI)
            CollectHeadPartCandidate(hdptFormID, visited, candidates, order, warnings, -1, state, useFaceGen, miscToParentEffective)
        Next
    End Sub

    Private Sub CollectHeadPartCandidate(hdptFormID As UInteger,
                                         visited As HashSet(Of UInteger),
                                         candidates As List(Of MainForm.MeshCandidate),
                                         ByRef order As Integer,
                                         warnings As List(Of ResolutionNotice),
                                         parentPartType As Integer,
                                         state As MainForm.NPCVisualState,
                                         Optional useFaceGen As Boolean = False,
                                         Optional miscToParentEffective As Dictionary(Of UInteger, Integer) = Nothing)
        If hdptFormID = 0UI Then Return
        If visited.Contains(hdptFormID) Then Return
        visited.Add(hdptFormID)

        ' ⛔⛔ LA SEDE ES LA QUE SABE SI UN FormID RESUELVE. Acá había un `GetRecord` + chequeo de firma
        ' ANTES de preguntarle a la sede, o sea el filtro que la sede vino a sacar, puesto de nuevo una
        ' línea antes: un FormID de BORRADOR no tiene record en ningún plugin, se iba por el `Return` y
        ' nunca llegaba a la sede. Peor que no haber convertido nada, porque el archivo parece convertido.
        ' Y este sitio era el que el usuario veía: un head part propio asignado al NPC apareció en la
        ' lista de Edit Face, resuelto y con su tipo, y NO SE DIBUJÓ — ni en el editor ni en el preview
        ' principal — porque el colector de mallas lo descartaba antes de mirarlo.
        Dim hdpt = _ctx.GetParsedHdpt(hdptFormID)
        If hdpt Is Nothing Then Return

        ' Extra parts (type=0/Misc) inherit the parent's type for color treatment.
        ' E.g. a hair extra part mesh needs the same hair palette remap as the main hair.
        ' Path principal: parent>=0 → cascade directo via HNAM recursion.
        ' Path top-level (parent=-1) con raw=0: si el merged list incluye un parent que declara
        ' este Misc en su HNAM (vanilla NPC.PNAM duplica hairlines típicamente), promovemos al
        ' effective de ese parent. Cierra el bug donde Hairline standalone en NPC.PNAM no
        ' cascadeaba si el visit order ponía el Misc antes del parent.
        ' Shared rule = single source of truth with the bake's EnumerateHdptChain.
        Dim effectivePartType = HeadPartResolver.ResolveEffectivePartType(hdpt.TipoDeParte(), parentPartType, hdptFormID, miscToParentEffective)

        ' NO agregar acá un gate por HDPT.RNAM: el motor NO filtra por "Valid Races" las head parts que un
        ' actor LLEVA — RNAM es filtro del CATÁLOGO del chargen (por eso los pickers sí lo aplican). Ponerlo
        ' en el render nos hacía más estrictos que el juego: los NPC de razas custom, cuyas razas se inyectan
        ' en las FormLists en RUNTIME por script, salían pelados. El gate real del motor es de RAZA
        ' (RACE.DATA bit 0x2) y lo aplica el caller. Ver 40-bake-reglas-comunes.md.
        AddHeadPartCandidate(hdpt, hdptFormID, effectivePartType, parentPartType >= 0, candidates, order, state, useFaceGen)

        ' Pass the effective type down so nested extras also inherit
        Dim childParentType = If(effectivePartType <> 0, effectivePartType, parentPartType)
        For Each extraPartFormID In hdpt.PartesExtra()
            CollectHeadPartCandidate(extraPartFormID, visited, candidates, order, warnings, childParentType, state, useFaceGen, miscToParentEffective)
        Next
    End Sub

    ''' <summary>The mesh candidate of one head part (its model; none without one), with the effective type its walk gave it - the one
    ''' place both walks add a head part (Fallout 4's CollectHeadPartCandidate, Skyrim SE's list in CollectHeadPartCandidates, S5 F5.4).</summary>
    Private Sub AddHeadPartCandidate(hdpt As Canon.IHdpt, hdptFormID As UInteger, effectivePartType As Integer, isHnamExtra As Boolean,
                                     candidates As List(Of MainForm.MeshCandidate), ByRef order As Integer,
                                     state As MainForm.NPCVisualState, useFaceGen As Boolean)
        If hdpt.ModelFileName <> "" Then
            ' El `_faceBones` (rig de los 68 huesos de cara: Jaw, LipUpper_L, Cheek_R…) es lo que permite
            ' que el FMRS deforme la malla. Se recolecta sólo si la raza tiene «Has Facial Rig»
            ' (MeshPathHelpers.FaceBonesDeHeadPart); `useFaceGen` acá sólo puede venir en False por el
            ' PreviewGenderOverride de los editores ARMA/ARMO ("Show other gender" dibuja una cabeza
            ' race-default del OTRO género, que no es la del NPC y no debe morfear con su FMRS).
            Dim dictKey = NameUtils.NormalizeDictionaryKeyWithMeshesPrefix(hdpt.ModelFileName)
            ' Camino head-bake: NO se redirige. Se dibuja la malla PLANA — que es lo que dibujan el motor y
            ' el CK — y el `_faceBones` queda como INSUMO para HeadBakeService. Medido: el FaceGeom del BA2 usa
            ' el UV del PLANO 227 a 0, y su base material es la del plano con el TNAM encima; dibujar el
            ' `_faceBones` hacía caer el body-weight sobre los 68 huesos de cara en vez de los ~10 del rig plano.
            ' Sólo FO4 (la regla pide una raza de Fallout 4). Sin insumo queda la malla plana con sus morphs de vértices.
            Dim faceBonesInputKey As String = ""
            If useFaceGen AndAlso NPC_Config.IsHeadBakeActive() Then
                faceBonesInputKey = MeshPathHelpers.FaceBonesDeHeadPart(RazaDe(state), dictKey)
            End If

            ' Head-rear nape body texture: the vanilla-UV nape mesh needs a vanilla-UV body texture.
            ' For ghoul females the live body path is CBBE's CBBE-UV body (UV-mismatched). The
            ' clone-to-disk fix (vanilla bytes under a distinct path key, to dodge the shared
            ' path-keyed GL texture cache) is applied per-shape in ApplyShapeMaterialOverrides via the
            ' candidate's HeadPartHdptFormID gate. UsesBodyTexture stays the raw record value here —
            ' the previous override-proxy forcing (HumanRace 0x13746 + is-override heuristic) is gone.
            Dim effectiveUsesBodyTexture = hdpt.UsaTexturaDelCuerpo()

            ' Trace del candidato HeadPart: qué HDPT, tipo raw/effective, mesh, el TXST (TNAM) y color.
            ' Se dibuja SIEMPRE la malla plana (head-bake); el `_faceBones` es insumo, no se dibuja.
            If Logger.Enabled Then
                Dim hdptEidC = If(hdpt.EditorID, "")
                Dim rawTypeC = hdpt.TipoDeParte()
                Dim effTypeC = effectivePartType
                Dim origMeshC = If(hdpt.ModelFileName, "")
                Dim finalKeyC = dictKey
                Dim fbInputC = faceBonesInputKey
                Dim tnamC = hdpt.TextureSet
                Dim colorC = hdpt.Color
                Dim ubtC = effectiveUsesBodyTexture
                Dim ufgC = useFaceGen
                Logger.LogLazy(Function() $"[HDPT-CAND] hdpt=0x{hdptFormID:X8} eid='{hdptEidC}' rawType={rawTypeC} effType={effTypeC} useFaceGen={ufgC} TNAM=0x{tnamC:X8} color=0x{colorC:X8} usesBodyTex={ubtC} mesh='{origMeshC}' dictKey='{finalKeyC}' faceBonesInput='{fbInputC}'")
            End If

            ' UseSolidTint ya NO se asigna acá: es propiedad calculada sobre HeadPartColorFormID (HDPT.CNAM),
            ' que sí se setea abajo. Este sitio usaba el flag DATA 0x10, gate que el corpus REFUTÓ (ninguna de
            ' las 5 HDPT con CNAM lo tiene seteado y el CK usó el CNAM igual) ⇒ el render caía al HCLF mientras
            ' el bake usaba el CNAM. Ver MainForm.MeshCandidate.UseSolidTint.
            candidates.Add(New MainForm.MeshCandidate With {
                .DictKey = dictKey,
                .FaceBonesDictKey = faceBonesInputKey,
                .SlotMask = 0UI,
                .Priority = 0,
                .Kind = MainForm.MeshCandidateKind.HeadPart,
                .HeadPartType = effectivePartType,
                .HeadPartTypeRaw = hdpt.TipoDeParte(),
                .HeadPartColorFormID = hdpt.Color,
                .TextureSetFormID = hdpt.TextureSet,
                .HeadPartHdptFormID = hdptFormID,
                .UsesBodyTexture = effectiveUsesBodyTexture,
                .Order = order,
                .RaceMorphTriPath = hdpt.ArchivoDeDeformacion(0UI),
                .ChargenMorphTriPath = hdpt.ArchivoDeDeformacion(2UI),
                .MeshMorphTriPath = hdpt.ArchivoDeDeformacion(1UI),
                .Hide = (effectivePartType = 7),
                .IsHnamExtra = isHnamExtra
            })
            order += 1
        End If
    End Sub

    ''' <summary>Particiones de head-part que oculta el headwear en Skyrim. Son DOS mecanismos y cada uno lee
    ''' una mascara DISTINTA: (a) oculta la particion del SLOT DE PELO, decidido con el BOD2 del <b>ARMO</b>
    ''' equipado; (b) al adjuntar el item cuyo owner es el slot de pelo, oculta ademas toda particion cuyo slot
    ''' este agrupado con el, y ese grupo sale del BOD2 del <b>ARMA</b>. Un slot declarado solo por el ARMO no
    ''' agrupa nada: una capucha con ARMO [31,42] y ARMA de slot 31 [31,41,43] oculta 41 y 43, pero el 42 no
    ''' oculta nada. Ver 23-armor-oclusion-sse-re.
    ''' <para>No incluye el bit de face-cull, que es whole-node y no per-particion. Friend Shared para que la
    ''' regla viva en UN sitio, compartido por el selector y el host de render.</para></summary>
    ''' <summary>⭐ LA sede del mapeo <b>tipo de head-part → canal de oclusión de la RACE</b>. El motor NO
    ''' aplica una máscara uniforme a todos los head-parts: cada canal que declara la raza tiene su tipo, y el
    ''' driver los recorre por separado (<c>Fallout4.exe 0x140506460</c>):
    ''' <code>
    ''' mov edx,3 ; call 0x140655760   → head-part TIPO 3, per-segmento con B y B+1  (race+0x1B4)
    ''' mov edx,4 ; call 0x140655760   → head-part TIPO 4, per-segmento con C        (race+0x1B8)
    ''' </code>
    ''' En Skyrim el maestro <c>0x1403C2940</c> hace lo mismo con un solo canal: <c>cmp dword [r8+0x6c],3</c>
    ''' elige EXCLUSIVAMENTE el tipo 3, y la raza no declara canal de vello facial.
    ''' <para>El canal se pide por el PartType <b>efectivo</b> (con herencia HNAM del padre) porque el motor
    ''' arrastra a las extra parts con el tipo de su padre: el walker FO4 <c>0x14064E570</c> recibe el MISMO slot y
    ''' el MISMO flag que calculó el padre y se los aplica a cada extra.</para>
    ''' <para>El face-cull (A) NO sale de acá: no es per-segmento sino un cull de nodo completo que cascadea a
    ''' todos los head-parts, y en la app lo resuelve el whole-hide de <see cref="TapadoPorLoPuesto"/>.</para>
    ''' <para>Devuelve 0 para cualquier otro tipo (ojos, cejas, cicatrices, nuca): el motor no les da canal
    ''' per-segmento, sólo los alcanza la cascada de A.</para></summary>
    Friend Shared Function HeadPartChannelMask(headPartType As Integer, hairMask As UInteger,
                                               facialHairMask As UInteger) As UInteger
        Select Case headPartType
            Case MainForm.HeadPartTypeHair : Return hairMask
            Case MainForm.HeadPartTypeFacialHair : Return facialHairMask
            Case Else : Return 0UI
        End Select
    End Function

    ''' <summary>Un objeto adjunto al biped, tal como lo ve el writer del attach: su clave de modelo (el
    ''' path del NIF, que es lo que el motor compara con <c>_stricmp</c>), la máscara de slots que declara su
    ''' ARMA, y la DNAM priority resuelta por género.</summary>
    Friend Structure AdjuntoDeBiped
        Public Key As String
        Public ArmaOwnSlots As UInteger
        ''' <summary>BOD2 del ARMO dueño, crudo. Lo consume <see cref="OccluderConDispositivo"/> para
        ''' reproducir el one-shot del writer del attach; no participa del reparto de slots.</summary>
        Public ArmoOwnSlots As UInteger
        ''' <summary>FormID del ARMA. El desalojo del PRIMER loop del writer compara el puntero
        ''' <c>TESModel*</c> de <c>entry+0x30</c> (<c>0x140359970 cmp [rbx],rbp</c>), o sea IDENTIDAD DE
        ''' OBJETO: dos ARMA distintas que apunten al mismo NIF no se desalojan juntas. Por eso el
        ''' desalojo va por este id y no por <see cref="Key"/> (el path), que es lo que compara la
        ''' fase 1 con <c>_stricmp</c>.</summary>
        Public ArmaId As UInteger
        ''' <summary>FormID del ARMO dueño. El writer saltea al ocupante cuando su parent ES ESTE ARMO
        ''' con la MISMA instancia (<c>0x1403598D8 cmp rcx,[rsi]</c> + <c>0x1403598E1 cmp [r14-0x10],rax</c>),
        ''' que es el caso de dos ARMA HERMANAS del mismo ARMO: la segunda no desaloja a la primera.
        ''' ⛔ Sin esto, la piel de SSE (<c>SkinNaked</c> ARMO {30,32,33,37} con NakedTorso/Hands/Feet) se
        ''' desaloja a sí misma y el cuerpo desnudo desaparece.</summary>
        Public ArmoId As UInteger
        ''' <summary>Ver <c>MainForm.MeshCandidate.ArmaTieneSwapDePielMasculina</c>. Es el desempate del
        ''' attach a IGUAL prioridad: el entrante gana sólo si el OCUPANTE tiene esta lista no vacía.</summary>
        Public TieneSwapDePiel As Boolean
        Public Priority As Integer
        ''' <summary>Its model is loaded and has no geometry (MeshCandidate.ModelWithoutShapes): the attach's phase 2 does not run for it (<see cref="SlotsDeFase2"/>). Known only once the NIF is
        ''' loaded: the render's table has it; the collector's, made before, leaves it False.</summary>
        Public WithoutGeometry As Boolean
        ''' <summary>The skin texture (TXST) a worn ARMA writes in the slots it takes; 0 = none (MeshCandidate.PielQueEscribe).</summary>
        Public Piel As UInteger
    End Structure

    ''' <summary>⭐ LA ley del estado del slot occluder, que el resolver <c>Fallout4.exe 0x14035E3B0</c> lee
    ''' en <c>0x14035E473 cmp table[D]+0x28, table[D]+0x10</c> y del que sale, complementado
    ''' (<c>0x14035E50C xor dil,1</c>), si el segmento tagueado con ese slot se dibuja.
    ''' <para><c>+0x28</c> es el ARMA y <c>+0x10</c> el ARMO, pero el writer <c>0x1403597E0</c> escribe el
    ''' ARMO en UN SOLO slot: barre ascendente (<c>0x1403599D4 xor esi,esi</c> …
    ''' <c>0x140359B38 cmp esi,0x20</c>) y el one-shot <c>0x1403599CA xor bl,bl</c> /
    ''' <c>0x140359B15 mov bl,1</c> se consume en el PRIMER slot que el ARMA ganó
    ''' (<c>0x1403599EA</c> + la prioridad de <c>0x140359A20</c>) y el ARMO también declara
    ''' (<c>0x140359AAB</c>). En los demás slots ganados queda el ARMA ⇒ los dos punteros DIFIEREN sólo en
    ''' ese primer slot.</para>
    ''' <para>⇒ True ⟺ el ítem que ganó el slot occluder lo registró como su primer slot compartido
    ''' ARMO∩ARMA. Slot vacío ⇒ los dos punteros nulos ⇒ iguales ⇒ False, que es el default del motor
    ''' (<c>0x14035E418 xor bpl,bpl</c>).</para>
    ''' <para>⛔ NO es identidad contra los default objects del Pipboy: el resolver no consulta ningún DFOB.
    ''' Y la ley resuelve sola el caso que antes pedía un strip: un uniforme que declara el 60 de incidente
    ''' tiene su primer slot compartido mucho antes (el 33), así que en el 60 le queda el ARMA y el
    ''' antebrazo-60 de las otras piezas sigue visible.</para></summary>
    Friend Shared Function OccluderConDispositivo(tabla As DuenosDeSlot, occluderSlotBit As UInteger) As Boolean
        If tabla Is Nothing OrElse occluderSlotBit = 0UI Then Return False
        For b As Integer = 0 To 31
            If (occluderSlotBit And (1UI << b)) = 0UI Then Continue For
            ' El estado es exactamente `table[D]+0x28 != table[D]+0x10`, y eso es el one-shot del ARMO
            ' que la tabla ya resolvió al escribir el slot. Recomputarlo acá sería tener la misma ley
            ' en dos lugares.
            Return tabla.ParentEsArmo(b)
        Next
        Return False
    End Function

    ''' <summary>⭐ LA sede de la tabla de dueños por biped-slot: <c>resultado(b)</c> = la clave de modelo del
    ''' adjunto que GANÓ el slot <c>30+b</c>, o <c>Nothing</c> si nadie lo ocupa.
    ''' <para>Replica el 2º loop del attach <c>SkyrimSE.exe 0x140218AE0</c> (@0x140218D00-0x140218DFD), que
    ''' recorre los 32 slots y para cada uno resuelve el ocupante: <c>cmp dl, byte [rbx+rbp+0x40]</c> con
    ''' <c>rbx = gender</c> compara la DNAM priority del candidato contra la del ocupante, y el <c>ja</c>
    ''' hace que el ocupante existente gane <b>sólo si tiene MÁS</b> prioridad. A IGUALDAD el motor NO se
    ''' queda con el último: consulta <c>ARMA.skinTextureSwapLists[0].forms.size()</c> del OCUPANTE
    ''' (SSE <c>0x140218D83 → 0x14027D200 → 0x140320390</c>; FO4 <c>0x140359A7E → 0x14045FDA0 →
    ''' 0x140589400</c>) y con 0 se queda el que YA ESTABA. Por eso <paramref name="adjuntos"/> se recibe EN
    ''' ORDEN DE ATTACH y el desempate mira <c>TieneSwapDePiel</c> del ocupante.</para>
    ''' <para>⛔ La PIEL va en la lista, y primero. En el motor el ARMA de la piel se adjunta como cualquier
    ''' otro y el writer le llena <c>entry+0x20</c> (el <c>TESModel*</c>) de cada slot que gana. Dejarla
    ''' afuera deja sin dueño los slots que sólo ella declara —medido: <c>NakedTorso</c> (00000D67) declara
    ''' BOD2 <c>0x174</c> = {32,34,35,36,38}— y entonces una prenda con una partición en uno de esos slots
    ''' se dibuja cuando el motor la oculta.</para></summary>
    ''' <summary>El resultado de reproducir el attach: por biped slot, quién quedó de dueño y con qué
    ''' estado. Es lo que el motor deja en la tabla del biped, no una máscara derivada.</summary>
    Friend NotInheritable Class DuenosDeSlot
        ''' <summary>Clave de modelo (path del NIF) del adjunto que ganó el slot; Nothing = nadie.</summary>
        Public ReadOnly Dueno(31) As String
        ''' <summary>FormID del ARMA dueña, para el desalojo por identidad de objeto del primer loop.</summary>
        Public ReadOnly ArmaId(31) As UInteger
        ''' <summary>FormID del ARMO que figura como <b>parent</b> de la entry, que es lo que compara el
        ''' skip de ARMA hermanas del primer loop (<c>0x1403598D8</c> / <c>0x140218BE2</c>). ⛔ No es
        ''' necesariamente el ARMO del DUEÑO: en SSE la rama de slot ARMO-sin-ARMA
        ''' (<c>0x140218DEE mov [rsi-8],r12</c>) estampa el parent de OTRO ARMO sin tocar al dueño, y desde
        ''' ahí este campo es el del estampador.</summary>
        Public ReadOnly ArmoId(31) As UInteger
        Public ReadOnly Prio(31) As Integer
        ''' <summary>El dueño registró su ARMO en este slot (el one-shot del writer). Es lo que distingue
        ''' <c>entry+0x10 == entry+0x28</c> de <c>!=</c>, y de ahí salen DOS cosas: el desalojo del primer
        ''' loop y el estado del slot occluder.</summary>
        Public ReadOnly ParentEsArmo(31) As Boolean
        ''' <summary>The owner's model has no geometry (AdjuntoDeBiped.WithoutGeometry).</summary>
        Public ReadOnly WithoutGeometry(31) As Boolean
        ''' <summary>El ARMA dueña trae NAM2 con FLST no vacía (el desempate a igual prioridad).</summary>
        Public ReadOnly TieneSwapDePiel(31) As Boolean
        ''' <summary>The skin texture (TXST) the last GARMENT that took the slot with one wrote there (Skyrim SE entry+0x28, 0x140218DBF..C8; Fallout 4 entry+0x28 = biped+0x38, 0x140359B28..2D: only a non-null
        ''' one is written). An eviction does not clear it (Skyrim SE 0x14021837B..84 clears the item, the ARMA and the model), so a garment without its own inherits it; 0 = none wrote: the actor's
        ''' skin, which the attach puts first. Read by the SkinTint shapes of the model that hangs from the slot (Skyrim SE 0x14021EEBE..F10, Fallout 4 0x140360E74..EDC).</summary>
        Public ReadOnly PielDePrenda(31) As UInteger
    End Class

    ''' <summary>⭐ LA sede de la tabla de dueños por biped-slot. Reproduce los DOS loops del writer del
    ''' attach —FO4 <c>0x1403597E0</c>, SSE <c>0x140218AE0</c>— en el orden real: la PIEL primero y los
    ''' ítems del inventario después, que es lo que hace el driver (<c>0x140506371 call 0x1403593D0</c>
    ''' con el ARMO de piel, y recién en <c>0x1405063B5 call 0x140659130</c> la lista, salteando la piel
    ''' en <c>0x1405063AA cmp rdi,[r8]</c>; en SSE <c>0x1403C5452 call 0x140218730</c> y después el loop
    ''' de <c>0x1403C5484</c>).
    ''' <para><b>Loop 1 — DESALOJO, sobre los slots que declara el ARMO entrante</b>
    ''' (<c>0x1403598B6 add rcx,0x1e0</c> + <c>call [vt+0x38]</c>). Mira el <c>+0x10</c> del ocupante
    ''' (<c>0x1403598CB mov rcx,[r14-0x18]</c>):</para>
    ''' <list type="bullet">
    ''' <item>ocupante cuyo parent es un ARMO (<c>0x1403598F8 cmp al,0x1d</c>) o un <c>0x22</c>: desaloja
    ''' <b>sin mirar prioridad</b> TODAS las entradas cuyo modelo sea el del ocupante
    ''' (<c>0x140359957 mov rbp,[r14+8]</c> → barrido de 44 en <c>0x140359970 cmp [rbx],rbp</c> →
    ''' <c>0x140359982 call 0x140358AB0</c>);</item>
    ''' <item>ocupante cuyo parent es un ARMA: desaloja ese slot sólo con prioridad ESTRICTAMENTE mayor
    ''' (<c>0x14035991A cmp bl,[…] / jbe</c>).</item>
    ''' </list>
    ''' <para>⛔ Sin este loop, una prenda no le podía sacar el slot a la piel y terminaba sin poseer NADA
    ''' —medido en el arnés de render: los guantes del raider quedaban en <c>covered = 0xBFFFFFFF</c>—. Y
    ''' el desempate por NAM2 no lo arregla: con el loop 1 puesto, en piel-contra-ropa el predicado ni
    ''' siquiera corre, porque el slot queda VACÍO antes del segundo loop.</para>
    ''' <para><b>Loop 2 — ESCRITURA</b>, ascendente sobre los 32 slots. ⛔ ACÁ LOS DOS MOTORES
    ''' <b>NO</b> HACEN LO MISMO, y por eso la función recibe el juego:</para>
    ''' <list type="bullet">
    ''' <item><b>FO4</b> (<c>0x1403599D4 xor esi,esi</c> … <c>0x140359B38 cmp esi,0x20</c>) tiene
    ''' <b>one-shot</b>: <c>0x1403599CA xor bl,bl</c> nace en 0, <c>0x140359A90 test bl,bl / jne</c> manda
    ''' directo a la rama parent=ARMA una vez gastado, y sólo <c>0x140359B15 mov bl,1</c> lo enciende, en
    ''' el PRIMER slot que el ARMA gana y el ARMO declara. Y el chequeo de "el ocupante gana por tener
    ''' MÁS" se RE-HABILITA con <c>bl≠0</c>: <c>0x140359A2A cmp [parent+0x1a],0x69 / je</c> ∨
    ''' <c>0x140359A30 test bl,bl / je</c>. Un slot que el ARMA no declara sale por
    ''' <c>0x1403599EF je 0x140359B32</c> = siguiente slot, sin más.</item>
    ''' <item><b>SSE</b> (<c>0x140218D00</c>…<c>0x140218DF9</c>) <b>no tiene one-shot</b>: no existe el
    ''' <c>bl</c>. En CADA slot ganado consulta el biped del ARMO (<c>0x140218D9D call 0x1401D2170</c>) y
    ''' escribe parent=ARMO (<c>0x140218DAC mov [rsi-8],r12</c>) o parent=ARMA
    ''' (<c>0x140218DA6 mov [rsi-8],rbp</c>) según ESE slot. El chequeo de prioridad se gatea SÓLO por el
    ''' tipo del parent del ocupante (<c>0x140218D44 cmp byte [rax+0x1a],0x66 / jne</c> — 0x66 =
    ''' TESObjectARMA), sin re-habilitación. Y tiene una rama que FO4 <b>no</b> tiene: un slot que el ARMO
    ''' declara y el ARMA no (<c>0x140218DCA</c>…<c>0x140218DEE mov [rsi-8],r12</c>) estampa parent=ARMO
    ''' sobre la entry <b>sin tocar</b> ni el ARMA (<c>[rsi]</c>) ni el modelo (<c>[rsi+8]</c>): le cambia
    ''' el parent al ocupante ajeno que sobrevivió al loop 1, y con eso el PRÓXIMO ítem lo cascadea en vez
    ''' de compararle prioridad.</item>
    ''' </list>
    ''' <para>El desempate a igual prioridad —<c>TieneSwapDePiel</c> del OCUPANTE— sí es común a los dos
    ''' (SSE <c>0x140218D83</c>, FO4 <c>0x140359A7E</c>).</para>
    ''' <para><b>⛔ LO QUE ESTE MODELO NO MODELA, dicho:</b></para>
    ''' <list type="bullet">
    ''' <item><b>El segundo predicado del loop 2.</b> Antes del reparto hay otro test —FO4
    ''' <c>0x1403599F5 cmp byte [rsp+0xb0],0 / je 0x140359A20</c>, SSE <c>0x140218D14</c>— cuyo bool sale de
    ''' <c>0x140D5CF40</c> (FO4): <c>mov rax,[rcx+0xb70] / test rax,rax / cmp rax,[rdx]</c>, o sea «este
    ''' biped ES el que el singleton guarda en +0xb70». Es un predicado de IDENTIDAD contra un biped
    ''' concreto (el revisor lo identificó como el de 1ª persona del jugador), así que para el biped de un
    ''' NPC es falso y la rama que gatea no corre. Se deja sin modelar A PROPÓSITO y por escrito.</item>
    ''' <item><b>El byte global que gatea el desalojo.</b> Todo el loop 1 pasa por
    ''' <c>0x140359924 cmp byte [0x1431EDE48],0</c> (y <c>0x14035994C</c>, <c>0x140359987</c>); en SSE es
    ''' <c>[0x1431DF320]</c> (<c>0x140218C2F</c>, <c>0x140218C5E</c>, <c>0x140218C9A</c>). El modelo asume
    ''' que vale 0. No está medido en runtime.</item>
    ''' <item><b>La INSTANCIA del parent.</b> FO4 compara el ARMO <i>y</i> la instancia
    ''' (<c>0x1403598E1 cmp [r14-0x10],rax</c>): el mismo ARMO con OTRA instancia NO se saltea. Acá sólo se
    ''' compara <c>ArmoId</c>, así que dos adjuntos del mismo ARMO en instancias distintas se tratan como
    ''' hermanos cuando el motor los trataría como ajenos.</item>
    ''' </list></summary>
    ''' <param name="juego">⛔ El motor entra UNA vez, acá: la ley del loop 2 difiere entre los dos y no
    ''' hay forma de derivarla de los datos. Los consumidores pasan <c>Config_App.Current.Game</c>; el gate
    ''' pasa los dos para poder ejercer las dos leyes en la misma corrida.</param>
    Friend Shared Function TablaDeDuenosPorSlot(adjuntos As IEnumerable(Of AdjuntoDeBiped),
                                                juego As Config_App.Game_Enum) As DuenosDeSlot
        Dim t As New DuenosDeSlot()
        If adjuntos Is Nothing Then Return t
        Dim esSse As Boolean = (juego = Config_App.Game_Enum.Skyrim)

        For Each a In adjuntos
            ' Loop 1: desalojo, recorriendo los slots que declara el ARMO entrante.
            For b As Integer = 0 To 31
                If (a.ArmoOwnSlots And (1UI << b)) = 0UI Then Continue For
                If t.Dueno(b) Is Nothing Then Continue For
                ' El motor saltea al ocupante en DOS casos: mismo ARMA (0x1403598EB cmp rdi,rcx), y
                ' parent == ESTE ARMO con la misma instancia (0x1403598D8 + 0x1403598E1) — que es la ARMA
                ' HERMANA del mismo ARMO. Comparar sólo el ARMA hacía que la segunda ARMA de un ARMO
                ' desalojara a la primera.
                If a.ArmaId <> 0UI AndAlso t.ArmaId(b) = a.ArmaId Then Continue For
                If t.ParentEsArmo(b) AndAlso a.ArmoId <> 0UI AndAlso t.ArmoId(b) = a.ArmoId Then Continue For
                Dim desalojaElModelo = t.ParentEsArmo(b)
#If DEBUG Then
                ' NpcModelMaterialGate [ot-ranura] (the skin under the power armor frame, pre-S7 paso 7e): the eviction of the whole model
                ' without the occupant's parent type (0x1403598F4..FE), the reading of re_pa_npc.md §A.5 that re\paso7e\re_piel_marco.md refutes
                If NpcGateMutant.Activo("desalojo-sin-tipo") Then desalojaElModelo = True
#End If
                If desalojaElModelo Then
                    ' Desaloja el MODELO entero del ocupante, en los 32 slots y sin mirar prioridad.
                    Dim victima As UInteger = t.ArmaId(b)
                    For k As Integer = 0 To 31
                        If t.Dueno(k) IsNot Nothing AndAlso t.ArmaId(k) = victima Then
                            t.Dueno(k) = Nothing : t.ArmaId(k) = 0UI : t.ArmoId(k) = 0UI : t.Prio(k) = 0
                            t.ParentEsArmo(k) = False : t.TieneSwapDePiel(k) = False
                        End If
                    Next
                ElseIf a.Priority > t.Prio(b) Then
                    ' Ocupante con parent ARMA: sólo lo desaloja una prioridad ESTRICTAMENTE mayor
                    ' (0x14035991A cmp bl,[…] / jbe).
                    t.Dueno(b) = Nothing : t.ArmaId(b) = 0UI : t.ArmoId(b) = 0UI : t.Prio(b) = 0
                    t.ParentEsArmo(b) = False : t.TieneSwapDePiel(b) = False
                End If
            Next

            ' Loop 2: escritura, ascendente sobre los 32 slots. La ley DIFIERE por motor (ver el doc).
            Dim armoYaPuesto As Boolean = False
            For b As Integer = 0 To 31
                Dim bit As UInteger = 1UI << b
                Dim armaDeclara As Boolean = (a.ArmaOwnSlots And bit) <> 0UI
                Dim armoDeclara As Boolean = (a.ArmoOwnSlots And bit) <> 0UI
                If Not armaDeclara Then
                    ' SSE-ONLY: slot del ARMO que el ARMA no declara. 0x140218DCA comprueba el biped del
                    ' ARMO, 0x140218DE1 re-comprueba el del ARMA, y 0x140218DEE mov [rsi-8],r12 estampa
                    ' parent=ARMO SIN tocar [rsi] (ARMA) ni [rsi+8] (modelo): el ocupante sigue siendo el
                    ' que estaba, pero pasa a contar como parent-ARMO para el loop 1 del PRÓXIMO ítem.
                    ' ⛔ FO4 NO tiene esta rama: 0x1403599EA call [ARMA+0x30 vt+0x38] y 0x1403599EF je
                    ' 0x140359B32 se van directo al siguiente slot.
                    If esSse AndAlso armoDeclara Then
                        ' ⛔ Corre TAMBIÉN con la entry vacía: 0x140218DCA…0x140218DEE nunca lee [rsi], así
                        ' que el motor estampa el parent sobre un slot sin dueño igual que sobre uno ocupado.
                        ' Acá es inerte por otro camino que allá pero con el mismo resultado: el loop 1 del
                        ' próximo ítem saltea el slot por `Dueno Is Nothing`, y el motor lo saltea porque el
                        ' modelo de la entry es nulo (0x140218C5A mov r12,[r14+8] / 0x140218C69 je).
                        ' ⛔ El ArmoId SÍ se toca: es el proxy de la identidad del parent que consume el skip
                        ' de hermanas (0x140218BE2 cmp rax,r12). Sin él, una ARMA del ARMO estampador
                        ' desalojaría al ocupante que el motor deja en paz.
                        t.ParentEsArmo(b) = True
                        t.ArmoId(b) = a.ArmoId
                    End If
                    Continue For
                End If
                ' El chequeo de "el ocupante gana por tener MÁS" se gatea distinto en cada motor: SSE mira
                ' sólo el tipo del parent del ocupante (0x140218D44 cmp [rax+0x1a],0x66 / jne); FO4 mira lo
                ' mismo (0x140359A2A, 0x69) PERO además lo re-habilita cuando el one-shot ya se gastó
                ' (0x140359A30 test bl,bl / je). Con el chequeo salteado, 0x140359A7A jne escribe con
                ' prioridades distintas EN CUALQUIER DIRECCIÓN — el entrante gana aunque el ocupante tenga más.
                Dim chequeaMayor As Boolean
                If esSse Then
                    chequeaMayor = Not t.ParentEsArmo(b)
                Else
                    chequeaMayor = (Not t.ParentEsArmo(b)) OrElse armoYaPuesto
                End If
                ' pre-S7 paso 7e (P-RANURA): the slot's rule, its one seat (0x140359A20..85 / 0x140218D44..83)
                If Not ArmoAddonLaw.GanaLaRanura(t.Dueno(b) IsNot Nothing, a.ArmaId <> 0UI AndAlso t.ArmaId(b) = a.ArmaId, chequeaMayor,
                                                 t.Prio(b), a.Priority, t.TieneSwapDePiel(b)) Then Continue For
                t.Dueno(b) = a.Key
                t.ArmaId(b) = a.ArmaId
                t.ArmoId(b) = a.ArmoId
                t.Prio(b) = a.Priority
                t.TieneSwapDePiel(b) = a.TieneSwapDePiel
                t.WithoutGeometry(b) = a.WithoutGeometry
                If a.Piel <> 0UI Then t.PielDePrenda(b) = a.Piel
                If esSse Then
                    ' SSE: parent por SLOT, sin memoria. 0x140218D9D pregunta por ESTE slot y de ahí sale
                    ' 0x140218DAC (ARMO) o 0x140218DA6 (ARMA). Dos slots compartidos ⇒ los DOS parent=ARMO.
                    t.ParentEsArmo(b) = armoDeclara
                Else
                    ' FO4: one-shot. 0x140359A90 test bl,bl salta la consulta una vez gastado, y
                    ' 0x140359B15 mov bl,1 la gasta en el primer slot compartido.
                    t.ParentEsArmo(b) = (Not armoYaPuesto) AndAlso armoDeclara
                    If t.ParentEsArmo(b) Then armoYaPuesto = True
                End If
            Next
        Next
        Return t
    End Function

    ''' <summary>Máscara de los slots que, para la malla <paramref name="shapeKey"/>, están en manos de OTRO
    ''' modelo — o sea los slots cuyas particiones el motor le oculta a esta malla.
    ''' <para>Es la regla neta de la fase 1 de <c>0x14021DAE0</c>: una partición queda visible si su slot lo
    ''' posee un ítem cuyo model path es el MISMO (<c>_stricmp(vf20(entry[slot]+0x20), vf20(entry[owner]+0x20)) == 0</c>,
    ''' import verificado en la IAT), y oculta si lo posee otro. El self-exclude sale gratis: los slots que
    ''' esta misma malla ganó tienen SU clave, así que no entran a la máscara.</para>
    ''' <para>Un slot SIN dueño SÍ entra acá, y es la segunda causa de HIDE del motor: con el modelo del
    ''' elemento nulo sale por el epílogo con el default en 0 ⇒ HIDE. Medido sobre los BSA vanilla de
    ''' Skyrim: 15 de 958 mallas ARMA tienen una partición en un slot que su BOD2 no declara, y las que
    ''' cambian son las que caen en un slot que NADIE ocupa —el 31 de <c>DragonplateBootsAA</c> y de los
    ''' <c>NakedDraugrBodyAA0x</c>, el 30 de <c>NakedFeetChild</c>, el 60 de
    ''' <c>DLC2ApocryphaBookWarpAddon01</c>— porque el pelo y la cabeza son head parts y no entran a esta
    ''' tabla. Comparación case-insensitive porque el motor usa <c>_stricmp</c>.</para></summary>
    Friend Shared Function SlotsCubiertosPorOtroModelo(tabla As DuenosDeSlot, shapeKey As String) As UInteger
        If tabla Is Nothing Then Return 0UI
        Dim owners = tabla.Dueno
        Dim m As UInteger = 0UI
        For b As Integer = 0 To 31
            Dim ok = owners(b)
            ' El motor tiene DOS causas de HIDE, no una. La segunda es el slot VACÍO, y sale por el mismo
            ' epílogo que la primera con el default en 0 (FO4 0x14035E4EE xor dil,dil / SSE 0x14021DAE0
            ' xor r14b,r14b): FO4 0x14035E563 cmp qword [rcx+r8+0x30], r12 + je, SSE 0x14021DC09
            ' cmp qword [r15+r13-0xdf0], 0. Sólo queda visible el slot que ocupa MI MISMO model path
            ' (FO4 0x14035E595 _stricmp + 0x14035E5A6 cmove edi,eax; SSE 0x1417C91E8 + 0x14021DC50).
            If ok Is Nothing OrElse Not String.Equals(ok, shapeKey, StringComparison.OrdinalIgnoreCase) Then
                m = m Or (1UI << b)
            End If
        Next
        Return m
    End Function

    ''' <summary>⭐ LA identidad de UNA pasada del writer del attach: el CANDIDATO (una ARMA de un ARMO
    ''' adjuntado). El writer corre una vez por cada ARMA de cada ARMO que se adjunta (FO4 0x1404629d0 →
    ''' 0x14045f270; SSE 0x14027EAE0 → 0x14027CD90), así que N shapes del mismo candidato son UNA pasada, la
    ''' misma ARMA en dos ARMO son dos, y la PIEL repetida en el outfit también son dos (ningún camino vivo
    ''' la saltea: FO4 0x1405235e0, SSE 0x1403C4080 / 0x1403C5484). Sin candidato resuelto, (ARMO, ARMA).
    ''' La usan los DOS lugares que arman la lista de adjuntos: el render y el colector.</summary>
    Friend Shared Function IdentidadDeAdjunto(candidato As MainForm.MeshCandidate,
                                              armoId As UInteger, armaId As UInteger) As Object
        If candidato IsNot Nothing Then Return candidato
        Return (armoId, armaId)
    End Function

    ''' <summary>⭐ LA sede de «¿el motor CARGA la malla de esta ARMA?». Devuelve el slot (0..31) de la
    ''' entrada de la tabla que la carga, o -1 si ninguna la carga — y entonces esa ARMA no se dibuja.
    ''' <para>FO4: el reconcile <c>0x140359BA0</c> sólo carga malla en las entradas cuyo parent es ARMO o
    ''' LIGH (<c>0x14035a1aa cmp dl,0x1d</c> / <c>cmp dl,0x22</c> / <c>jne 0x14035a7d6</c>, que no crea
    ''' 3D), y el writer da parent=ARMO UNA sola vez por ARMA, en el primer slot que gana y que su ARMO
    ''' declara (<c>0x140359aab</c> bt sobre el BOD2 del ARMO → <c>0x140359afb</c> … <c>0x140359b15
    ''' mov bl,1</c>). SSE: el rebuild <c>0x140218E50</c> clona la malla por CADA entrada cuyo item es
    ''' ARMO o LIGH (<c>0x1402193D6</c>–<c>0x1402193E2</c>); una entrada con item=ARMA
    ''' (<c>0x140218DA6</c>) no se carga.</para>
    ''' <para>⇒ Una ARMA que perdió esa entrada —desalojada por el loop 1 (FO4 <c>0x140359982</c>, SSE
    ''' <c>0x140218C95</c>) o PISADA por el loop 2 (FO4 <c>0x140359b17</c>, SSE <c>0x140218DB0</c>, que no
    ''' tocan el 3D)— no se dibuja aunque siga dueña de otros slots; y una ARMA cuyo BOD2 no comparte ningún
    ''' slot con el de su ARMO no se dibuja nunca. Nada más oculta un ítem entero: el worn mask (FO4
    ''' <c>0x14051F530</c>, SSE <c>0x14022B5A0</c>) sólo toca el nodo de la cara.</para>
    ''' <para><see cref="DuenosDeSlot.ParentEsArmo"/> es exactamente ese estado en los dos juegos: FO4 lo
    ''' escribe con el one-shot y SSE por slot, más la estampa de la rama ARMO-sin-ARMA
    ''' (<c>0x140218DEE</c>), que deja cargar la malla del DUEÑO que ya estaba porque el rebuild lee el
    ''' part de la entrada, no el del ARMO estampador.</para></summary>
    Friend Shared Function EntradaQueCargaElModelo(tabla As DuenosDeSlot, armaId As UInteger) As Integer
        If tabla Is Nothing OrElse armaId = 0UI Then Return -1
        For b As Integer = 0 To 31
            If tabla.Dueno(b) IsNot Nothing AndAlso tabla.ArmaId(b) = armaId AndAlso tabla.ParentEsArmo(b) Then Return b
        Next
        Return -1
    End Function

    ''' <summary>pre-S7 paso 7e (rev7e-01): the slot of an ARMO's INSTANCE on one of its ARMA - the entry of <paramref name="tabla"/> whose
    ''' ARMA is <paramref name="armaId"/> with <paramref name="armoId"/> as parent, -1 when none. Fallout 4's writer writes the parent and
    ''' the instance together, once per pass, in the first slot the ARMA wins that the ARMO declares (0x140359A90..B15); a later pass of the
    ''' same ARMA under another ARMO takes the entry back and rewrites both (0x140359A6A), and the entry's pieces are the instance's that
    ''' wrote it (0x14035A6C2 -&gt; 0x14035F550). EntradaQueCargaElModelo asks the other question - whose model loads, by the ARMA alone.</summary>
    Friend Shared Function EntradaDeLaInstancia(tabla As DuenosDeSlot, armoId As UInteger, armaId As UInteger) As Integer
        If tabla Is Nothing OrElse armaId = 0UI Then Return -1
        For b As Integer = 0 To 31
            If tabla.Dueno(b) IsNot Nothing AndAlso tabla.ArmaId(b) = armaId AndAlso tabla.ArmoId(b) = armoId AndAlso tabla.ParentEsArmo(b) Then Return b
        Next
        Return -1
    End Function

    ''' <summary>⭐ Fase 2 del attach: los OTROS slots que GANÓ el mismo adjunto que ganó el slot de pelo.
    ''' <para>Transcripción del bucle de <c>SkyrimSE.exe 0x14021DAE0</c>:</para>
    ''' <code>
    ''' 0x14021DD2A  cmp [race+0x130], r12d    ; sólo si ownerSlot == B (el canal de pelo)
    ''' 0x14021DD3A  lea rbp, [r13+0x18]       ; &amp;entry[0]+0x18
    ''' 0x14021DD40  cmp edi, r12d / je        ; saltea i == B
    ''' 0x14021DD4D  mov rax, [rcx+r13+0x18]   ; entry[B]+0x18 = el ARMA que GANÓ el slot de pelo
    ''' 0x14021DD52  cmp [rbp], rax / jne      ; sólo los slots cuyo dueño es ESE MISMO ARMA
    ''' 0x14021DD97  mov r8d, edi              ; el walker recibe UN slot por llamada, no una máscara
    ''' </code>
    ''' <para>⛔ Son los slots GANADOS, no los DECLARADOS: <c>entry+0x18</c> lo escribe el writer sólo en
    ''' los slots que el ARMA declara Y gana (<c>0x140218D00</c> → <c>0x140218DB0 mov [rsi],rbp</c>). Y es
    ''' el ARMA GANADOR del slot de pelo, no todas las que lo declaran.</para>
    ''' <para>⛔ Acá había un <c>hide = hide Or m</c> sobre la BOD2 completa de CADA ARMA que intersectara
    ''' el canal: sumaba de más por los dos ejes. Medido sobre los 151 OTFT vanilla en los que un ARMA gana
    ''' el 31, la ley vieja y la nueva difieren en 4, y en 2 de ésos la diferencia cae en un slot que
    ''' existe de verdad en particiones de head parts (<c>DLC2TemplePriestHood</c> y
    ''' <c>DLC2ClothesSkaalHat</c>, por el 43 de una segunda ARMA que ni siquiera gana).</para></summary>
    ''' <summary>⭐ UNA sede para "quién participa de la tabla de bipeds". Lo consumen los DOS caminos que
    ''' arman adjuntos —el colector (<c>MeterAdjunto</c>) y el render (<c>Adjuntar</c>)— y el bucle que
    ''' reparte la máscara per-slot; antes cada uno tenía su propio predicado y por eso divergían.
    ''' <para>La ley no es de la app: el motor adjunta el ARMO de PIEL del WNAM
    ''' (FO4 <c>0x140506371 call 0x1403593D0</c>, SSE <c>0x1403C5452 call 0x140218730</c>) y después los
    ''' ítems del INVENTARIO equipado (<c>0x1405063B5 call 0x140659130</c>). Los head parts tienen su
    ''' propio driver (<c>0x140506460</c>) y los <see cref="MainForm.MeshCandidateKind.Attachment"/> montan
    ''' por SOCKET: no están en la tabla, y el resolver per-slot recorre LA TABLA
    ''' (FO4 <c>0x14035E3B0</c>, único caller <c>0x14035EEBA</c> dentro del loop por entrada;
    ''' SSE <c>0x14021DAE0</c>), así que a un chunk el motor NUNCA le corre oclusión por segmento.</para>
    ''' <para>⛔ Medido con el barrido del visor sobre el corpus: sin este corte, los chunks recibían
    ''' <c>0xFFFFFFFF</c> —no son dueños de nada— y con la ley de "slot huérfano = CUBIERTO" perdían cada
    ''' sub-segmento cuyo userIndex cayera en [30,61] aunque NO sean biped slots: 2248 líneas en 219 de
    ''' 2109 NPC de Fallout (Mr. Handy 1058, Sentry Bot 330, Synth Gen1 300, Protectron 290, Assaultron
    ''' 204, Vertibird 48, Nick Valentine 18).</para></summary>
    Friend Shared Function EsAdjuntoDeBiped(kind As MainForm.MeshCandidateKind) As Boolean
        Return kind = MainForm.MeshCandidateKind.Skin OrElse kind = MainForm.MeshCandidateKind.Outfit
    End Function

    Friend Shared Function SlotsDeFase2(tabla As DuenosDeSlot, hairBit As UInteger) As UInteger
        If tabla Is Nothing OrElse hairBit = 0UI Then Return 0UI
        Dim owners = tabla.Dueno
        Dim b0 As Integer = -1
        For b As Integer = 0 To 31
            If (hairBit And (1UI << b)) <> 0UI Then b0 = b : Exit For
        Next
        If b0 < 0 OrElse owners(b0) Is Nothing Then Return 0UI
        ' ⛔ La fase 2 corre en el RESOLVER de la entrada que TIENE 3D, y compara el slot de ESA entrada con el
        ' canal (FO4 0x14035E6EF cmp [race+0x1b4],r13d con r13d = slot de la entrada; SSE 0x14021DD2A con
        ' r12d = ídem). Y el resolver sólo se llama sobre entradas cargadas: parent ARMO/LIGH (FO4
        ' 0x14035a1aa → 0x14035a4b9, reuse 0x140359d44) / item ARMO/LIGH (SSE 0x1402193D6, reuse 0x14021903A).
        ' ⇒ si el slot del canal lo posee una ARMA con parent/item = ARMA —sin nodo—, la fase 2 NO corre.
        ' Sin esta guarda se zapeaba la cara bajo una prenda que ni se dibuja (DLC1ClothesMothPriestBlindfold
        ' sobre un argoniano: cejas 258/258 ocultas).
        If Not tabla.ParentEsArmo(b0) Then Return 0UI
        ' And it runs BY GEOMETRY: the resolver is called once per skinned direct child of the model's root it hangs (FO4 0x14035ED40..EECA, the call 0x14035EEBA; SSE 0x14021D6FF..70A, one per
        ' geometry AttachSkinnedObject mounts). A model without any - the raider's power helmet, whose plates are its OMODs - runs it no time, and hides nothing of the head by it.
        Dim sinGeometria = tabla.WithoutGeometry(b0)
#If DEBUG Then
        ' OclusionCanonicaGate [R]'s directed mutant: the phase counted for a model without geometry
        If NpcGateMutant.Activo("fase2-sin-geometria") Then sinGeometria = False
#End If
        If sinGeometria Then Return 0UI
        ' ⛔ La comparación va por IDENTIDAD DE ARMA, no por path: el motor compara el puntero de
        ' entry+0x18 (0x14021DD4D / 0x14021DD52), así que dos ARMA distintas con el mismo NIF NO se
        ' agrupan. El path sólo se usa en la fase 1, que sí compara con _stricmp.
        Dim armaDelPelo As UInteger = tabla.ArmaId(b0)
        Dim m As UInteger = 0UI
        For b As Integer = 0 To 31
            If b = b0 Then Continue For
            If owners(b) IsNot Nothing AndAlso tabla.ArmaId(b) = armaDelPelo Then m = m Or (1UI << b)
        Next
        Return m
    End Function

    ''' <summary>La máscara que oculta particiones de head part: el slot de pelo si algún ARMO equipado lo
    ''' declara (mecanismo (a), la worn mask), más la fase 2 (mecanismo (b), <see cref="SlotsDeFase2"/>).</summary>
    Friend Shared Function HeadPartHideMask(hairBit As UInteger, wornMask As UInteger,
                                            tabla As DuenosDeSlot) As UInteger
        If hairBit = 0UI Then Return 0UI
        Return (wornMask And hairBit) Or SlotsDeFase2(tabla, hairBit)
    End Function

    ''' <summary>Resolve which candidates win their biped-slot tournament. What the winners hide of the head is not decided here: it depends on the garments in view (<see cref="TapadoPorLoPuesto"/>).
    ''' <para>⛔ Ya NO devuelve el worn mask ni los BOD2 de las piezas ganadoras: eso alimentaba el campo
    ''' `HeadOcclusionMask`, que era una foto del set de ítems tomada en tiempo de RESOLUCIÓN y competía con
    ''' la que el render recompone en cada apply desde los ítems EFECTIVAMENTE dibujados (que es lo único
    ''' que respeta los toggles). Un solo productor de esa máscara: ApplyRenderToggleVisibility.</para></summary>
    Private Function SelectWinningCandidates(candidates As List(Of MainForm.MeshCandidate),
                                             sinColgar As List(Of EquipResolver.EquipItem),
                                             avisos As List(Of ResolutionNotice),
                                             ByRef tablaDelAttach As DuenosDeSlot,
                                             ByRef prendas As List(Of (EquipMask As UInteger, Addons As List(Of MainForm.MeshCandidate))),
                                             Optional adentro As Boolean = False) As List(Of MainForm.MeshCandidate)
        Dim selected As New List(Of MainForm.MeshCandidate)

        ' HDPT type=7 Meatcaps used to be filtered here. Now they pass through to the render
        ' pipeline and are marked in result.ShapeMeatcap so the "Render gore" toggle governs
        ' their visibility uniformly with the BSSubIndex SECTIONCAP/TORSOCAP shapes. The
        ' candidate.Hide flag survives through to ApplyShapeGeometry → ShapeMeatcap mapping.
        Dim visibleCandidates = candidates.ToList()

        ' Primera pasada: candidates CON slot.
        ' Skin candidates (NPC_.WNAM / RACE.WNAM via state.SkinFormID) representan la base body
        ' geometry del NPC — NO son piezas equipables que compitan por slots con outfits/armor.
        ' El esquema del record confirma que NPC_.WNAM y RACE.WNAM son slots
        ' dedicados ("Skin" ARMO), distintos del inventory de outfits. Cita engine doc Steam/Nexus
        ' habla de "vault suit + something else" — outfit vs outfit, nunca outfit vs body skin.
        ' Conceptualmente: un actor SIEMPRE tiene body mesh; un outfit lo CUBRE visualmente, no
        ' lo desequipa. `unequipall` deja al NPC en NakedTorso/NakedHands, no invisible.
        ' Por lo tanto: Skin candidates bypasean la slot conflict resolution. Siempre se aceptan
        ' enteros, y quedan fuera del torneo. Si la piel
        ' se DIBUJA lo decide el render con la tabla de dueños (NpcMeshCollector.EntradaQueCargaElModelo):
        ' el motor la adjunta primero y un worn item le saca la entrada que carga su malla.
        Dim skinCandidates = visibleCandidates.Where(Function(c) c.Kind = MainForm.MeshCandidateKind.Skin).ToList()
        Dim nonSkinCandidates = visibleCandidates.Where(Function(c) c.Kind <> MainForm.MeshCandidateKind.Skin).ToList()
        For Each skinC In skinCandidates
            selected.Add(skinC)
        Next

        Dim slottedCandidates = nonSkinCandidates.Where(Function(c) c.SlotMask <> 0UI).ToList()

        ' La resolución de conflicto de slots vive en EquipResolver (FO4_Base_Library), para que el render y la pestaña
        ' Create del editor de outfits usen las MISMAS reglas del motor.
        ' Se resuelve a nivel ARMO EQUIPADO, no por ARMA: el motor hace mutex sobre el BOD2 del item
        ' equipado como unidad — el ARMO entero gana o pierde. Alimentar las ARMA sueltas al resolver dejaba
        ' que un ARMO PARCIALMENTE perdedor conservara las ARMA cuyos slots no chocaban con el ganador (un
        ' outfit que pierde el torso pero conserva sus guantes), lo que diverge del juego Y de la pestaña
        ' Create. Por eso se agrupan por ARMO dueño, se resuelve con la UNIÓN de slots del grupo y su Order
        ' más temprano, y recién después se expande el grupo ganador de vuelta a sus ARMA.
        ' Un candidate sin ARMO dueño es su propio grupo unitario. Las ARMA hermanas de un ARMO van todas en su grupo (HermanasQueSeEmiten): acá
        ' ninguna ARMA compite con sus hermanas; las decide el writer sobre el attach entero (duenosDelTorneo, más abajo, y el render).
        Dim armoGroups As New List(Of List(Of MainForm.MeshCandidate))
        Dim groupByArmo As New Dictionary(Of UInteger, List(Of MainForm.MeshCandidate))
        For Each c In slottedCandidates
            If c.SourceFormID = 0UI Then
                armoGroups.Add(New List(Of MainForm.MeshCandidate) From {c})
            Else
                Dim grp As List(Of MainForm.MeshCandidate) = Nothing
                If Not groupByArmo.TryGetValue(c.SourceFormID, grp) Then
                    grp = New List(Of MainForm.MeshCandidate)
                    groupByArmo(c.SourceFormID) = grp
                    armoGroups.Add(grp)
                End If
                grp.Add(c)
            End If
        Next
        ' LEY ÚNICA (EquipResolver, FO4_Base_Library). Un EquipItem por ARMO equipado: EquipMask = BOD2 crudo del ARMO (con la que el motor decide
        ' el mutex, en los DOS juegos) · OcclusionMask = lo que el render venía usando como SlotMask (ARMA ∪ headwear del ARMO), que es la que
        ' consumen la categoría de display y la UI de outfits.
        Dim equipItems = armoGroups.Select(Function(g) New EquipResolver.EquipItem With {
            .ArmoFormID = g.First().SourceFormID,
            .Order = g.Min(Function(c) c.Order),
            .EquipMask = g.First().ArmoOwnSlotMask,
            .OcclusionMask = g.Aggregate(0UI, Function(acc, c) acc Or c.SlotMask),
            .Tag = g,
            .IsActorSkin = g.First().SourceFormID <> 0UI AndAlso skinCandidates.Any(Function(c) c.SourceFormID = g.First().SourceFormID)}).Concat(sinColgar).ToList()
        ' inside the power armor they come put on already, in more steps than an outfit (LeyDeServoarmadura.Puestas)
        Dim slotResolution As New EquipResolver.EquipResolution
        If adentro Then slotResolution.Winners.AddRange(equipItems.OrderBy(Function(x) x.Order)) Else slotResolution = EquipResolver.Resolve(equipItems)
        For Each it In slotResolution.Winners
            selected.AddRange(DirectCast(it.Tag, List(Of MainForm.MeshCandidate)))
        Next
        AvisarLoQueNoSeVe(sinColgar, slotResolution, avisos)
        Dim deQuienSeAvisa = slotResolution.Winners
#If DEBUG Then
        ' EstadoAbGate --notices [ntc-worn]'s directed mutant: the notices of the whole outfit
        If NpcGateMutant.Activo("notices-of-the-whole-outfit") Then deQuienSeAvisa = equipItems
#End If
        If Not adentro Then AvisarPlacasSinMarco(deQuienSeAvisa, avisos)
        ' Máscaras que consume HeadPartHideMask (mecanismo b): el BOD2 del ARMA de cada pieza renderizada,
        ' NO su SlotMask (que es ARMA ∪ bits headwear del ARMO). El writer de la tabla del biped
        ' (SSE @0x140218DB0) guarda el ARMATURE en `entry+0x18` recorriendo los bits del ARMA; un bit que sólo
        ' declara el ARMO nunca escribe `+0x18` y por lo tanto no agrupa ni oculta nada.
        ' Cada candidate ya es un armature filtrado por raza/género = el que el engine adjuntaría.
        ' ⛔ Ya NO es una lista de BOD2 de ARMA: la fase 2 del motor pregunta por el ARMA que GANÓ el slot
        ' de pelo y por los OTROS slots que ESA ganó, así que lo que hace falta es la TABLA DE DUEÑOS, no
        ' las máscaras declaradas. Se arma con la misma sede que usa el render (TablaDeDuenosPorSlot) y en
        ' el mismo orden de attach.
        Dim adjuntosDelTorneo As New List(Of AdjuntoDeBiped)
        ' Un adjunto por pasada del writer: la sede es IdentidadDeAdjunto, la misma que usa el render.
        Dim armasDelTorneo As New HashSet(Of Object)
        Dim MeterAdjunto As Action(Of MainForm.MeshCandidate) =
            Sub(c As MainForm.MeshCandidate)
                Dim a = AdjuntoDe(c)
                If Not a.HasValue Then Exit Sub
                If Not armasDelTorneo.Add(IdentidadDeAdjunto(c, c.SourceFormID, c.ArmorAddonFormID)) Then Exit Sub
                adjuntosDelTorneo.Add(a.Value)
            End Sub
        ' ⛔ LA PIEL PRIMERO, igual que el render y que el motor: el driver adjunta el ARMO de piel en
        ' 0x140506371 (FO4) / 0x1403C5452 (SSE) ANTES del loop de ítems. Sin ella la tabla del collect y
        ' la del render serían la misma ley con entradas distintas.
        For Each c In candidates
            If c.Kind = MainForm.MeshCandidateKind.Skin Then MeterAdjunto(c)
        Next
        For Each it In slotResolution.Winners
            For Each c In DirectCast(it.Tag, List(Of MainForm.MeshCandidate))
                MeterAdjunto(c)
            Next
        Next
        Dim duenosDelTorneo = TablaDeDuenosPorSlot(adjuntosDelTorneo, Config_App.Current.Game)
        tablaDelAttach = duenosDelTorneo
        ' pre-S7 paso 7e (rev7e-01): the instance's slot of every attached ARMA and the ARMO's further piece passes, from THIS table - the
        ' whole attach, before any NIF loads; the passes go into the slotless pass below, as the collector's first set
        InstanciasDelAttach(skinCandidates.Concat(slotResolution.Winners.SelectMany(Function(it) DirectCast(it.Tag, List(Of MainForm.MeshCandidate)))).ToList(),
                            duenosDelTorneo, visibleCandidates)
        ' what hides the head is what is WORN, seen or not (FO4 0x14051F530, SSE 0x14022B5A0): a garment with no model for the race hides the hair all the same, with the box it would have if it were seen (user decision of
        ' 31-dec-2026; 1.10: what a box turns off covers nothing)
        prendas = slotResolution.Winners.Select(Function(it) (EquipMask:=it.EquipMask, Addons:=If(it.DrawsNothing,
            New List(Of MainForm.MeshCandidate) From {New MainForm.MeshCandidate With {.Kind = MainForm.MeshCandidateKind.Outfit, .SourceFormID = it.ArmoFormID, .SlotMask = it.EquipMask, .ArmoOwnSlotMask = it.EquipMask}},
            DirectCast(it.Tag, List(Of MainForm.MeshCandidate))))).ToList()
#If DEBUG Then
        ' EstadoAbGate --head-cover [hc-boxes]'s directed mutant: only what is seen hides
        If NpcGateMutant.Activo("unseen-hides-nothing") Then prendas = prendas.Where(Function(x) x.Addons.Any(Function(c) c.DictKey <> "")).ToList()
#End If

        ' Per-segment "covered by OTHER items" occlusion (ORDER / other-items rule, engine owner-slot
        ' branch 0x14035E54B) is NOT precomputed here anymore: it is rebuilt every render by
        ' ApplyRenderToggleVisibility from the items CURRENTLY rendered, so a render toggle that hides an
        ' item drops its slots from the occluding set: it reads the garments this returns.

        ' Pasada 2 - slotless NO-Skin: HeadParts y Attachments (chunks de robot/pack via socket).
        ' Qué de un head part tapa lo puesto NO se decide acá: depende de las prendas a la vista (TapadoPorLoPuesto).
        ' Los Attachments entran con SlotMask=0 + Kind=Attachment y no participan del conflicto de slots
        ' (montan por socket, no por slot de armadura). Marcarlos Kind=Skin los hacia entrar en la pasada 0 Y
        ' aca (double-add); el Kind propio elimina ese caso por construccion.
        ' La exclusion de Kind=Skin sigue haciendo falta: los Skin con SlotMask=0 ya se aceptaron en la pasada 0.
        For Each slotlessCandidate In visibleCandidates.Where(Function(c) c.SlotMask = 0UI AndAlso c.Kind <> MainForm.MeshCandidateKind.Skin).OrderBy(Function(c) c.Order)
            If slotlessCandidate.Kind = MainForm.MeshCandidateKind.HeadPart Then slotlessCandidate.TagsDeCabeza = TagsDeCabezaDe(slotlessCandidate)
            selected.Add(slotlessCandidate)
        Next

        Return selected.OrderBy(Function(c) c.Order).ToList()
    End Function

    Private Function NombreDeArmo(fid As UInteger) As String
        Dim edid = _ctx.PluginManager.GetRecord(fid)?.EditorID
        Return If(String.IsNullOrEmpty(edid), fid.ToString("X8"), edid)
    End Function

    ''' <summary>Tells which garment is worn and not seen, and what it took off: the game does the same, so it is information.</summary>
    Private Sub AvisarLoQueNoSeVe(sinColgar As List(Of EquipResolver.EquipItem), res As EquipResolver.EquipResolution, avisos As List(Of ResolutionNotice))
        If avisos Is Nothing Then Return
        For Each it In sinColgar
            Dim saca = res.Losers.Where(Function(x) res.TakenOffBy(x) Is it).Select(Function(x) NombreDeArmo(x.ArmoFormID)).Distinct().ToList()
            If saca.Count > 0 Then avisos.AddOnce(ResolutionNotice.Info($"{NombreDeArmo(it.ArmoFormID)} has no model for this race; it is worn unseen and takes off {String.Join(", ", saca)}, as in the game.").OfGarment(it.ArmoFormID))
        Next
    End Sub

    ''' <summary>Servoarmadura (decision of the user of 21-dec): an actor outside the power armor that wears power armor pieces and no frame -
    ''' loose plates its outfit brings - is drawn as the game hangs them (§11.4, re_segunda_vestida.md §4: the bones its skeleton lacks hang from
    ''' [biped+8], §11.7), and the bar says that those plates need the frame. Of what is worn, <paramref name="puestas"/>, not of what another garment took off (user decision of 31-dec-2026). Fallout 4 only
    ''' (no other game has the keywords).</summary>
    Private Sub AvisarPlacasSinMarco(puestas As List(Of EquipResolver.EquipItem), avisos As List(Of ResolutionNotice))
        If avisos Is Nothing OrElse puestas.Count = 0 OrElse Config_App.Current Is Nothing OrElse Config_App.Current.Game <> Config_App.Game_Enum.Fallout4 Then Return
        Dim obj = LeyDeServoarmadura.Objetos(_ctx.PluginManager)
        If obj.KeywordDeArmadura = 0UI OrElse obj.KeywordDeMarco = 0UI Then Return
        Dim sueltas As New List(Of String)
        For Each it In puestas
            Dim a = _ctx.GetParsedArmoEfectivo(it.ArmoFormID)
            If Not LeyDeServoarmadura.EsDeServoarmadura(a, obj.KeywordDeArmadura) Then Continue For
            If LeyDeServoarmadura.KeywordsDe(a).Contains(obj.KeywordDeMarco) Then Return       ' a frame is worn: no loose plates
            sueltas.Add(NombreDeArmo(it.ArmoFormID))
        Next
        If sueltas.Count > 0 Then avisos.AddOnce(ResolutionNotice.Info($"Power armor: {String.Join(", ", sueltas)} need the power armor frame; drawn without it, as the game does."))
    End Sub

    ''' <summary>THE ONE LAW OF WHAT THE GARMENTS HIDE OF A HEAD PART, both games: the whole piece (Oculta) or, of a Fallout 4 hair with the two parts, one of them (Recorte). <paramref name="worn"/> = the BOD2 of
    ''' the garments in view (<see cref="NpcRenderHost.ConstruirAdjuntos"/>.GroupSlots) and <paramref name="tabla"/> their table of owners: a garment hides what it hides while it is seen, whatever its box - a power
    ''' armor's helmet obeys «Render armor» -, and gives it back when it goes (user decision of 29-dec-2026). Asked each time a box changes, by <see cref="NpcRenderHost.DecidirLaCabeza"/>; per segment the rest
    ''' is hidden by CoveredSlotsMask, from the same two inputs. The race's channels: <paramref name="rd"/>.</summary>
    Friend Shared Function TapadoPorLoPuesto(c As MainForm.MeshCandidate, rd As MainForm.PreviewResolutionResult, worn As UInteger, tabla As DuenosDeSlot) As (Oculta As Boolean, Recorte As HairZapParts)
        Dim occluded As Boolean = False, recorte As HairZapParts = HairZapParts.None
        ' WORN MASK DEL MOTOR — OR del BOD2 de los ARMO EQUIPADOS, y NADA de la ARMA. Verificado byte-level
        ' en el Fallout4.exe instalado: `0x14051F530` recorre la lista de ítems equipados del actor 3D
        ' (`[actor3D+0xF8]`, count `+0x68` / data `+0x58`, stride 0x10), saltea LIGH/WEAP/AMMO y por cada uno
        ' llama al virtual `vtable+0x238` = `GetBipedObjectSlotMask 0x140313B80`, que es
        ' `[AsBipedObjectForm(this)+8]` — para un ARMO, su BOD2. Una ARMA nunca está en esa lista.
        ' El driver de oclusión de head-parts `0x140506460` testea contra ESA máscara los tres canales que
        ' declara la RACE (A face-cull `race+0x1B0`, B pelo `+0x1B4` y su B+1, C barba `+0x1B8`).
        ' La oclusion la declara la RACE, no una lista fija de slots: RACE.DATA trae tres campos que mapean
        ' (v -> slot 30+v) el slot cuya cobertura oculta cada canal (face-cull, pelo, barba). Varian por raza,
        ' asi que NUNCA se hardcodean los valores humanos. Ver 23-armor-oclusion-fo4-re.
        ' Por tipo (0/1 y los extra parts nunca ocluyen):
        '   3 Hair       : per-segmento y uniforme; la pieza entera cae si se cubre el face-cull o todas sus
        '                  particiones. RENDER-ONLY: el bake tiene su propia regla fiel al CK.
        '   4 FacialHair : misma ley que el pelo, con UNA sola llamada (Fallout4.exe 0x140506863) y el canal C: cull de
        '                  NODO si la malla no trae el tag C, per-segmento si lo trae, y face-cull por encima.
        '                  Sus extras HNAM reciben el MISMO slot y flag (0x140506898 call 0x14064E570).
        ' ⛔ LO QUE NO SE MODELA DE ESTE DRIVER, con número:
        '   · DOS máscaras `worn` para un solo flag del motor: el cull de nodo usa el BOD2 del ARMO
        '     (0x14051F5A0 call [vt+0x238]) y el per-segmento del render usa el SlotMask (ARMA ∪ ARMO).
        '     Medido sobre todo el load order: UN solo ARMO difiere en el canal C —
        '     DLC04_Armor_Pack_Heavy_Helmet 0102740F, cuyo ARMA 01036F37 declara el 48 y el ARMO no—.
        '     Preexistente; ahí el driver muestra y el render de la app oculta.
        '   · El FALLBACK a la head part por defecto de la RAZA cuando el NPC no trae el tipo
        '     (0x1405066CD call 0x1406448B0 → 0x1405066DB call 0x14068B670). No se modela. El builder
        '     de la cabeza sólo inyecta los defaults de raza cuando el PNAM está VACÍO
        '     (0x1406ED97D movzx edx,[r14+0x2e8] / test dl,dl / je → 0x140658F20), así que con head
        '     parts propios el nodo no existe y los dos walkers vuelven sin tocar nada.
        '   · Tres caminos de 0x14064E480 que sólo alcanzan mallas de MODS: nodo sin geometría
        '     ([vt+0x40] nulo, 0x14064E4A2 ⇒ el motor no hace NADA y acá se cullearía), malla con
        '     varias shapes (el motor toma UN nodo por nombre y acá se une el tag de todas), y
        '     sub-segmento con boneID = −1 (0x1416C38B6 compara sólo el primer dword y no mira el
        '     boneID; GetBipedObjects sí filtra). Medido: 69/69 MODL de tipo 4 y 179/179 de tipo 3
        '     tienen exactamente una geometría; 2 records con boneID = −1 en 365 NIF, los dos de un mod.
        '   6 Eyebrows   : oculto si lo equipado cubre el slot de face-cull.
        '   9 HeadRear   : NUNCA, es geometria base del craneo.
        ' Rama por juego: FO4 intersecta lo equipado con el canal de pelo; SSE usa el BOD2 completo del item
        ' que ocupa el slot de pelo, no la union de lo equipado (ver HeadPartHideMask).
        ' FO4: los tres canales se testean contra el WORN MASK DEL MOTOR (BOD2 de los ARMO equipados), no
        ' contra `occupiedSlots` (que trae además los bits de la ARMA). Medido: 8 ARMO vanilla declaran el
        ' slot 32 en su ARMA y NO en su ARMO (Armor_HazmatSuit(+Damaged), Clothes_RaiderMod_Hood1/2/3,
        ' Armor_Raider_GreenHoodGasmask, Armor_Power_Raider_Helm, Clothes_InstituteWorkerwithHelmet) — con
        ' ellos puestos ocultábamos ceja, barba, sombra de boca y pelo que el motor NO oculta.
        ' SSE, LA MISMA máscara: el master 0x1403C2940 hace 0x1403C29C0 call 0x14022B5A0 (GetWornMask), cuyo
        ' visitor 0x1402422F0 ORea [AsBipedObjectForm(ítem)+8] de los ítems del INVENTARIO equipado — BOD2 de
        ' ARMO, nunca de ARMA — y testea A en 0x1403C29E8 y B en 0x1403C2A7B contra ESA. ⛔ Acá estaba
        ' `occupiedSlots` (geometría de ARMA ∪ ARMO ∩ cabeza), con la nota de que era inerte porque ningún
        ' ARMA vanilla declara el 30 sin su ARMO. Sólo se había medido el 30: con el 31 (el canal de pelo)
        ' son 22 ARMO equipables —10 máscaras de Dragon Priest, 13 de Miraak, 3 de acólito,
        ' DLC1ClothesMothPriestBlindfold, DLC2CultistRobes— cuyo ARMA declara el 31 y su ARMO no.
        ' La máscara contra la que se testean los canales de head-part, en LOS DOS juegos, es <worn>.
        Dim hairBitB = rd.HeadHairFirstBit, hairBitB1 = rd.HeadHairSecondBit
        Dim hairCovered As UInteger
        If Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then
            ' El canal de pelo de SSE es UN bit (no hay B+1 allá), y es justo `hairBitB`: (a) el worn mask
            ' sobre B ∪ (b) la fase 2, que corre DESPUÉS del master (0x1403C5504 → 0x1403C552D) y por eso
            ' sus HIDE quedan.
            hairCovered = HeadPartHideMask(hairBitB, worn, tabla)
        Else
            hairCovered = worn And rd.HeadHairSlotMask
        End If
        Dim hasFaceGenHead As Boolean = (worn And rd.HeadFaceCullMask) <> 0UI
        ' Las DOS particiones del canal de pelo. ⛔ Son B y B+1 DE LA RAZA, no los slots 30 y 31: el motor
        ' lee el canal de RACE.DATA+0x34 y hace las dos llamadas con B (0x140506733) y B+1 (0x1405067A3).
        ' Medido sobre los 115 RACE del load order de FO4: B vale 0 en 11 razas, 1 en 31 y −1 en 73, así que
        ' con las constantes de slot 30/31 puestas las 31 razas de B=1 —cuyo canal es {31,32}— se testeaban
        ' contra el canal equivocado.
        ' ⛔ Con B = −1 el primer bit es 0 pero el SEGUNDO **no**: el motor calcula B+1 sin guard
        ' (0x14050677B lea esi,[r13+1] da 0, 0x140506782 cmp esi,0x1f no salta, 0x140506789 shl eax,cl da
        ' el bit 0) ⇒ el segundo canal de una raza sin pelo es el SLOT 30. Ver RaceUtil.RaceHairSecondBit,
        ' que es la sede de eso; acá no se re-enuncia.
        Dim hairTopCovered As Boolean = (hairCovered And hairBitB) <> 0UI
        Dim hairLongCovered As Boolean = (hairCovered And hairBitB1) <> 0UI

        ' Oclusion de head parts en Skyrim: la RACE declara DOS biped objects, no los tres de FO4 -
        ' A = cabeza, B = pelo. Si A esta cubierto hay cull de nodo completo de la cabeza y CASCADEA a
        ' todo head part (ojos, cejas, cicatrices). Si no, solo el canal de pelo pasa por el hider, y
        ' es PER-PARTICION: ese zap lo hace el RENDER, no este codigo.
        ' El fallback de nodo completo aplica SOLO a geometria de pelo SIN dismember: ojos, cejas y
        ' cicatrices vanilla no traen dismember, asi que si los tapara, cualquier casco los haria
        ' desaparecer. Por eso los no-pelo solo caen por A.
        If Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then
            ' 0 fuera de la rama de pelo: los no-pelo no leen el NIF (no lo necesitan).
            Dim partitionMask As UInteger = 0UI
            If hasFaceGenHead Then
                ' A (Head, RACE +0x12C) cubierto → whole-node cull de la cabeza; eyes/brows/etc. cascadean.
                occluded = True
            ElseIf c.HeadPartType = MainForm.HeadPartTypeHair Then
                ' Sólo el canal de pelo (B, RACE +0x130) pasa por el hider per-partición SSE 0x1403CC770.
                ' Las hairline vanilla llegan como HDPT rawType=0 (Misc) extras de un padre type=3;
                ' effectivePartType las promueve a Hair, así que HeadPartTypeHair las agarra.
                partitionMask = c.TagsDeCabeza
                If partitionMask = 0UI Then
                    ' Sin BSDismember, la geometría entera toma el flag del worn mask sobre B
                    ' (0x1403CC8C0–0x1403CC8D3), y la fase 2 no la toca (su walker sólo oculta
                    ' particiones). ⛔ Acá estaba `hairCovered <> 0`, que sumaba los bits de la fase 2.
                    occluded = (worn And hairBitB) <> 0UI
                ElseIf (partitionMask And (Not hairCovered)) = 0UI Then
                    occluded = True                           ' todas las particiones cubiertas → no renderiza nada
                Else
                    occluded = False                          ' sobreviven hermanas → el render zapea per-partición
                End If
            Else
                ' Eyes / Eyebrows / Scar / Face / Misc no-pelo: en SSE sólo los tapa el face-cull (A),
                ' ya resuelto arriba. No hay canal propio (la RACE de Skyrim no declara facial-hair
                ' biped object) y su geometría vanilla no trae BSDismember, así que NO cascadean con el pelo.
                occluded = False
            End If
            ' el recorte (Top/Long) es un mecanismo FO4; en SSE el zap es per-partición BSDismember en el render.
        Else
        ' Los addons (extras declarados por el padre, o Misc top-level) están exentos de la oclusión
        ' de headwear normal: sólo los tapa un casco full-face. Cubre los dos caminos por los que un
        ' addon llega al render — como extra de un padre (hairlines, mouth shadow, AO/wet) o suelto
        ' en el record del NPC/RACE sin figurar como extra de nadie.
        ' Oclusión de pelo: per-segmento, uniforme a main y hairline, y dirigida por la RACE. Cada
        ' partición se oculta ⟺ su slot está cubierto Y cae en el canal de pelo de ESTA raza; una
        ' pieza con una sola partición cubierta deja asomar la otra (zap parcial, no ocultar entera).
        ' La hairline lleva el MISMO tag de slots que el main, así que sigue la misma regla, no la
        ' inversa. La pieza entera cae si se cubre el face-cull o si se cubren TODAS sus particiones.
        ' RENDER-ONLY: el bake usa su propia regla fiel al CK.
        Dim hairSlotMask As UInteger = c.TagsDeCabeza And (hairBitB Or hairBitB1)
        ' ⭐ CULL DE NODO ENTERO del pelo, y SÓLO eso. Cada llamada a 0x14064E480 hace su propio
        ' `xor r14b,r14b` (0x14064E4CC), así que el fallback dispara POR TAG y no por malla: si el
        ' tag de ESA llamada no aparece en ningún segmento, cae al SetAppCulled del nodo entero
        ' (0x14064E531 test r14b,r14b / 0x14064E540 call [rax+0x168]). El driver hace DOS llamadas
        ' sobre el MISMO nodo —tag B en 0x140506733 y tag B+1 en 0x1405067A3, con el nodo recargado
        ' de [rsp+0x90] en 0x140506790— así que el cull que queda en pie es el de la ÚLTIMA que no
        ' encontró su tag, y B+1 corre segunda. Con los dos tags presentes no hay cull de nodo.
        ' ⛔ El toggle PER-SEGMENTO no va acá: ya lo aplica el render (NpcRenderHost pone
        ' CoveredSlotsMask = occupiedVisible ∩ canal y SegmentoOculto oculta el segmento t ⟺ el
        ' worn set cubre t). Escribirlo también en este flag sería la misma ley en dos lugares.
        ' ⛔ SIN un `bit <> 0` delante de cada rama: las dos llamadas del driver corren SIEMPRE, y
        ' con la máscara del canal en 0 (bit fuera de [0,31]) el tag no puede estar en la malla ⇒
        ' cuenta como AUSENTE y el cull queda en covered(0) = False, que es des-cullear. Filtrar por
        ' bit <> 0 mandaba el caso B = 31 a la otra rama y lo culleaba por covered(B), donde el motor
        ' lo des-cullea en la segunda llamada.
        Dim cullDeNodoPelo As Boolean = False
        If (hairSlotMask And hairBitB1) = 0UI Then
            cullDeNodoPelo = (worn And hairBitB1) <> 0UI
        ElseIf (hairSlotMask And hairBitB) = 0UI Then
            cullDeNodoPelo = (worn And hairBitB) <> 0UI
        End If
        ' ⛔ EL GATE ES EL TIPO, no "traer un tag del canal". El driver busca explícitamente el
        ' head part de TIPO 3 (0x1405066B5 mov edx,3 / 0x1405066BD call 0x140655760), le resuelve el
        ' nodo por el nombre de hdpt+0x170 (0x1405066FD call 0x1417A0F50) y sólo a ESE nodo —y a sus
        ' extras HNAM, 0x140506738 mov eax,[rbp+0x88]— le aplica B (0x140506733) y B+1 (0x1405067A3).
        ' Sin este gate, en las 31 razas con B=1 el canal es {31,32} y una sombra de boca o un AO de
        ' ojos (biped 32) entraba a la rama del pelo y se cullearía por covered(31). El tipo EFECTIVO
        ' ya trae a los hairlines como 3, que es justo lo que hace el loop de extras del motor.
        If c.HeadPartType = MainForm.HeadPartTypeHair AndAlso hairSlotMask <> 0UI Then
            ' MODELO POR PARTICIÓN — pelo under-helmet de FO4. Una pieza {30,31} tiene dos particiones:
            ' TOP (biped 30, corona) y LONG (biped 31). Main y hairline IGUALES: zap del TOP si el
            ' worn set cubre slot 30 (dentro del canal de pelo), zap del LONG si cubre slot 31. Saca la
            ' partición cubierta y deja la otra. Si AMBAS deben zapearse, un zap parcial dejaría el ring
            ' compartido (v30∩v31) → se oculta la mesh entera vía Oculta. Face-cull (A)
            ' cubierto gana sobre todo: pieza entera oculta. Piezas de UNA partición ({30}-only /
            ' {31}-only) siguen la regla de su único slot (oculto ⟺ ese slot cubierto en el canal).
            Dim hasBothHairParts As Boolean =
                (hairSlotMask And hairBitB) <> 0UI AndAlso (hairSlotMask And hairBitB1) <> 0UI
            If hasFaceGenHead OrElse cullDeNodoPelo Then
                ' Face-cull (A) o cull de nodo por tag ausente → pieza entera oculta, sin zap.
                occluded = True
            ElseIf hasBothHairParts Then
                ' Pieza {30,31}: zap del TOP si slot 30 cubierto en el canal de pelo, zap del LONG si
                ' slot 31 cubierto. Si ambos → oculta entera (el zap Both dejaría el ring compartido).
                If hairTopCovered Then recorte = recorte Or HairZapParts.Top
                If hairLongCovered Then recorte = recorte Or HairZapParts.Long
                If recorte = HairZapParts.Both Then
                    occluded = True
                    recorte = HairZapParts.None
                End If
            Else
                ' Pieza de una sola partición. El cull de nodo por el tag QUE LE FALTA ya se
                ' resolvió arriba (cullDeNodoPelo); su propio tag lo apaga el render per-segmento.
                ' ⛔ Acá estaba `occluded = (hairSlotMask And hairCovered) = hairSlotMask`, que sólo
                ' miraba SU slot y por eso dejaba visible el pelo cuando el sombrero cubría el OTRO
                ' tag del canal —el caso de las 4 mallas de chicos ({31}: BoyHair01/02,
                ' GirlHair01/02, medido) con cualquiera de los 56 ARMO que cubren 30 sin 31.
                occluded = False
            End If
        ElseIf c.HeadPartType = MainForm.HeadPartTypeHair Then
            ' Hair (effective type 3) with NO biped segments (hairSlotMask=0): las DOS llamadas del
            ' driver caen al fallback de nodo entero, así que gana la segunda ⇒ covered(B+1), que es
            ' justo lo que devuelve cullDeNodoPelo con la máscara de tags vacía. ⛔ Antes acá había
            ' `(hairCovered <> 0)`, o sea covered(B) OR covered(B+1), que es la ley del OTRO caso.
            ' Medido sobre los BA2 de FO4: de las 198 MODL de pelo vanilla, las 179 que se hallaron
            ' en el archivo traen segmentos y NINGUNA cae en esta rama (las otras 19, de DLC03, no
            ' estaban en el BA2 barrido). O sea que sólo la tocan mallas de mods.
            ' Checked by EFFECTIVE type and
            ' BEFORE the addon branch below, so it also catches hair sub-parts that come in as rawType=0
            ' / HNAM-extras — e.g. KS Hairdos "Aikea" main hair (rawType=3) AND its "AikeaHeadband"
            ' (rawType=0, effType=3). Both are part of the hair and the helmet hides them together.
            occluded = hasFaceGenHead OrElse cullDeNodoPelo
        ElseIf c.HeadPartType = MainForm.HeadPartTypeFacialHair Then
            ' ⭐ LA BARBA Y SUS EXTRAS, por el MISMO camino y con la MISMA ley que el pelo.
            ' El driver resuelve el nodo de la barba (0x14050682A lea rdx,[rsi+0x170] →
            ' 0x140506838 call 0x1417A0F50), toma C de la raza (0x14050683D mov ebp,[race+0x1b8]),
            ' arma el flag "el worn cubre C" (0x140506855 test edi,edx / 0x14050685C setne bl) y
            ' llama al MISMO walker que el pelo (0x140506863 call 0x14064E480). Y acto seguido
            ' recorre SUS EXTRAS HNAM (0x140506868 mov eax,[rsi+0x88] … 0x140506898 call
            ' 0x14064E570) pasándoles el MISMO slot y el MISMO flag, cada uno con su propia
            ' búsqueda de tag.
            ' ⛔ ACÁ ESTABA EL DEFECTO: esta rama iba DESPUÉS de la de addons, así que todo extra
            ' HNAM (rawType 0) se desviaba a `occluded = hasFaceGenHead` y nunca veía el canal C.
            ' Medido vanilla (indexado SECUENCIAL de los PerSegmentData, que es lo que hace
            ' 0x1416C3889 [starts[seg]]+1): 43 HDPT de tipo 4 y 29 extras HNAM distintos. De los
            ' padres, 21 traen el tag 48 y 22 traen {32,33}; de los 29 extras, NINGUNO trae el 48
            ' —todos traen {32,33}—. Contra 47 ARMO que declaran el 48 sin el 32. Resultado del
            ' defecto: se ocultaba la barba y su hairline se dibujaba ATRAVESANDO la capucha. Es el
            ' mismo defecto que ya se había arreglado para el pelo, con la rama de barba
            ' interceptada un renglón antes.
            ' ⛔ Y NO es whole-hide incondicional: 0x14064E480 oculta POR SEGMENTO cuando el tag
            ' está (0x14064E512 test bpl,bpl → 0x1416C34B0 hide / 0x1416C3320 show) y sólo cullea el
            ' nodo cuando el tag FALTA. Con el tag presente el per-segmento lo hace el render
            ' (CoveredSlotsMask ∩ C), así que acá sólo queda el cull por tag ausente — exactamente
            ' la estructura de cullDeNodoPelo. ⛔ Y esto SÍ cambia el mecanismo en vanilla: de los
            ' 43 padres de tipo 4, **21 traen el tag 48** (BigBeard01–21), así que pasan de
            ' whole-hide a per-segmento. En pantalla coinciden porque cada una es un único segmento
            ' 48, pero el mecanismo es el del motor y no el nuestro. Los 29 extras no traen el 48
            ' ⇒ siguen cayendo por cull de nodo, que es justo lo que arregla el defecto de arriba.
            ' ⛔ Los 22 padres `Beard*` y los 29 extras traen {32,33}: a ésos el único mecanismo
            ' per-segmento que los alcanza es la FASE 2, que se aplica en el render.
            Dim tagsDeBarba As UInteger = c.TagsDeCabeza And rd.HeadFacialHairMask
            Dim cullDeNodoBarba As Boolean =
                tagsDeBarba = 0UI AndAlso (worn And rd.HeadFacialHairMask) <> 0UI
            occluded = hasFaceGenHead OrElse cullDeNodoBarba
        ElseIf c.IsHnamExtra OrElse c.HeadPartTypeRaw = 0 Then
            ' Addon NO-pelo NI barba (mouth shadow / eye AO-wet, biped 32): sólo el full-face cull
            ' lo tapa. Los extras de pelo y de barba ya salieron por sus ramas, con el tipo EFECTIVO
            ' heredado del padre — que es lo que hacen los dos loops de extras del driver.
            occluded = hasFaceGenHead
        Else
            ' A (face-cull) cascadea a TODO head part, sin excepción de tipo. El motor cullea el
            ' NODO DE CABEZA entero y vuelve sin tocar nada más:
            '   0x140506648 test edi,edx / 0x14050664C mov dl,1 / 0x14050664E call r8 (= [vt+0x168],
            '   SetAppCulled) / 0x140506651 jmp al epílogo.
            ' Ese nodo es el que se busca por el nombre de la BSFixedString 0x1430EC988, inicializada
            ' en 0x14006E490 con [0x142506540] -> 0x142505838 = "BSFaceGenNiNodeSkinned", y TODOS los
            ' head parts cuelgan de él: el builder 0x1406EDA92-0x1406EDAAB los recorre SIN mirar el
            ' tipo y cada uno entra por 0x1406EE0E0 -> 0x1406EE388 (lo nombra con hdpt+0x170) ->
            ' 0x1406EE4EC AttachChild bajo ese padre. Medido además sobre las 1094 mallas FaceGeom
            ' del BA2: eyes hijo directo en 1094/1094, mouth 1077, head 1077, head rear 1063,
            ' gore 1014, hair 993, facial hair 473.
            ' ⛔ NO hay excepción para el meatcap (tipo 7): que el driver lo busque desde la raíz 3D
            ' (0x1405068D0 con rcx=[rsp+0x38]) no dice dónde cuelga — 0x1417A0F50 busca por NOMBRE
            ' entre descendientes. En la app lo sigue gobernando "Render gore" por encima de esto.
            ' ⛔ Acá había un término `canalPropio` con HeadPartChannelMask. Quedó MUERTO: esa
            ' función sólo devuelve distinto de 0 para los tipos 3 y 4, y los dos tienen ahora su
            ' propia rama arriba —con la ley completa, no con un whole-hide—. Dejarlo era la misma
            ' ley en dos lugares y con dos resultados distintos.
            occluded = hasFaceGenHead
        End If
        End If
        Return (occluded, recorte)
    End Function

    ''' <summary>The slots a head part's own mesh is tagged with, as the law above reads them: its dismember partitions for a Skyrim SE hair, its biped segments for a Fallout 4 hair or beard; 0 for the rest, which the law
    ''' does not ask.</summary>
    Private Function TagsDeCabezaDe(c As MainForm.MeshCandidate) As UInteger
        Dim esPelo = c.HeadPartType = MainForm.HeadPartTypeHair
        If Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then Return If(esPelo, CandidatePartitionSlotMask(c), 0UI)
        Return If(esPelo OrElse c.HeadPartType = MainForm.HeadPartTypeFacialHair, CandidateTagsEnCanal(c, UInteger.MaxValue), 0UI)
    End Function

    ''' <summary>Los bits DEL CANAL DE PELO DE LA RAZA que la malla del candidato ocupa. ⛔ El canal entra
    ''' por parámetro (<paramref name="canal"/> = B ∪ B+1 de RACE.DATA+0x34 para el pelo, C de +0x40 para la barba): antes acá estaban escritos
    ''' los slots 30 y 31, que sólo son el canal de las razas con B=0. Los tags se leen de la malla y se
    ''' recortan al canal QUE SE LE PASE —el de pelo (B ∪ B+1) o el de barba (C)—, así que una malla que
    ''' no toca ese canal da 0. ⛔ Eso YA NO alcanza para dejar
    ''' afuera a los head parts que no son pelo: con B=1 el canal es {31,32} y la sombra de boca / el AO de
    ''' ojos (biped 32) SÍ dan distinto de 0. Quien los deja afuera es el gate por TIPO del consumidor
    ''' (<c>HeadPartType = HeadPartTypeHair</c>), que es lo que hace el driver en 0x1405066B5.
    ''' Drives the RENDER hair-occlusion rule: a hair piece is hidden ⟺ the worn mask covers ALL the
    ''' hair slots the piece occupies OR the face-cull slot.
    ''' Reads the mesh NIF from FilesDictionary (same path bake/render use: FilesDictionary_class.GetBytes
    ''' on the normalized DictKey), finds each BSSubIndexTriShape, and unions its segment biped objects via
    ''' <see cref="BSTriShapeGeometry.GetBipedObjects"/>. Works for a hair's main mesh and each hairline
    ''' (every hairline is its own candidate/mesh). Non-hair head parts (mouth shadow / eyes → biped 32)
    ''' return 0. If the mesh can't be read / has no segments → 0 (safe under-hide: show the hair).
    ''' RENDER-ONLY: the bake (FaceGenBuilder) keeps its own CK-faithful biped30only rule.</summary>
    Private Function CandidateTagsEnCanal(candidate As MainForm.MeshCandidate,
                                          canal As UInteger) As UInteger
        If candidate Is Nothing OrElse canal = 0UI Then Return 0UI
        Dim meshKey = NameUtils.NormalizeDictionaryKeyWithMeshesPrefix(candidate.DictKey)
        If String.IsNullOrEmpty(meshKey) Then Return 0UI

        ' La caché guarda los tags CRUDOS de la malla (propiedad del archivo); el recorte al canal se hace
        ' al salir, porque el canal es de la raza y dos razas distintas comparten la misma malla.
        Dim cached As UInteger
        If _candidateTagsEnCanalCache.TryGetValue(meshKey, cached) Then Return cached And canal

        ' La lectura del archivo vive en SlotsDeLaMalla (sede única, compartida con el resolvedor de
        ' material y con el editor). Acá sólo queda la caché y el recorte al canal. Malla ilegible ⇒
        ' Nothing ⇒ 0, igual que antes (safe under-hide: se muestra el pelo).
        Dim result As UInteger = If(SlotsDeLaMalla.DeLaMalla(meshKey, SlotsDeLaMalla.ModoDeLectura.SegmentosBiped)?.Mascara, 0UI)

        _candidateTagsEnCanalCache(meshKey) = result
        result = result And canal
        Return result
    End Function

    ''' <summary>Slot-30-relative mask (bit i = biped slot 30+i) of every BSDismemberSkinInstance partition
    ''' across all shapes of the candidate's mesh. Drives the Skyrim head-part occlusion rule: the engine's
    ''' per-partition ApplyOcclusionToGeometry (0x1403CC770) hides only the partition whose folded slot is
    ''' covered, so we need the mesh's full partition slot set to know whether ANY partition survives the
    ''' worn set. Cada BodyPart se pliega con <see cref="BipedSlots.FoldPartitionBodyPart"/> —⛔ la ley del
    ''' plegado NO se re-enuncia acá, ni en código ni en prosa— y se acepta sólo en [30,61]. In Skyrim meshes are BSTriShape/BSDynamicTriShape with a
    ''' BSDismemberSkinInstance (not the FO4 BSSubIndexTriShape that CandidateTagsEnCanal reads).
    ''' 0 = no dismember on any shape (ambiguous with "no valid partitions" — both fall back to whole-node
    ''' cull, exactly as the engine's SetAppCulled fallback does). If the mesh can't be read → 0.</summary>
    Private Function CandidatePartitionSlotMask(candidate As MainForm.MeshCandidate) As UInteger
        If candidate Is Nothing Then Return 0UI
        Dim meshKey = NameUtils.NormalizeDictionaryKeyWithMeshesPrefix(candidate.DictKey)
        If String.IsNullOrEmpty(meshKey) Then Return 0UI

        Dim cached As UInteger
        If _candidatePartitionSlotMaskCache.TryGetValue(meshKey, cached) Then Return cached

        ' La lectura del archivo (y el plegado, y el filtro [30,61]) viven en SlotsDeLaMalla: sede única.
        ' Malla ilegible ⇒ Nothing ⇒ 0, que es el mismo valor que «leída y sin particiones» y cae en el
        ' fallback de cull de nodo entero del motor (SetAppCulled), igual que antes.
        Dim result As UInteger = If(SlotsDeLaMalla.DeLaMalla(meshKey, SlotsDeLaMalla.ModoDeLectura.ParticionesDismember)?.Mascara, 0UI)

        _candidatePartitionSlotMaskCache(meshKey) = result
        Return result
    End Function

    ''' <summary>Friend (was Private) so the headless <c>--slot-diag</c> mode (Program.vb) can run the
    ''' REAL classification over Skyrim.esm ARMOs to confirm/verify the game-aware slot mapping without
    ''' rendering. Pure function of (SlotMask, Kind).</summary>
    Friend Shared Function ClassifyShapeCategory(candidate As MainForm.MeshCandidate) As MainForm.ShapeRenderCategory
        If candidate.Kind = MainForm.MeshCandidateKind.HeadPart Then Return MainForm.ShapeRenderCategory.HeadPart
        ' servoarmadura §11.1 (decision of the user of 20-dec, sv-02): EVERY power armor piece obeys the «Armor» box, before its slot (the frame
        ' covers 33, 34, 35 and 60 and the helmet 30 to 32 and 46 to 52: by slot they went to «Underarmor» and «Headwear»)
        ' (decision of the user of 21-dec: the race's skin is no piece the box hides - Varham, whose race skin is a frame, keeps his race's body)
        Dim laPielTambien = False
#If DEBUG Then
        ' mutant pa-piel-con-la-casilla (CierreEnLoteNpcGate --pa casilla, [pa-casilla] race skin): the race's skin obeys the box too
        laPielTambien = NpcGateMutant.Activo("pa-piel-con-la-casilla")
#End If
        If candidate.EsDeServoarmadura AndAlso (candidate.Kind <> MainForm.MeshCandidateKind.Skin OrElse laPielTambien) Then Return MainForm.ShapeRenderCategory.ArmorOver

        ' Máscaras derivadas de la TABLA AUTORITATIVA por-juego (BipedSlots.RegionMask, sourced de
        ' los nombres oficiales de biped-object flags del esquema de cada juego — NO heurística).
        ' Aplicar la
        ' semántica FO4 sobre datos SSE clasificaba mal TODO (medido con --slot-diag): armadura de cuerpo
        ' Skyrim (slot 32) → Headwear → auto-oclusión = "armadura oculta"; cuerpo desnudo (32) → Other.
        Dim BODY_MASK As UInteger = BipedSlots.RegionMask(BipedSlots.BipedRegion.Body)
        Dim HAND_MASK As UInteger = BipedSlots.RegionMask(BipedSlots.BipedRegion.Hands)
        Dim U_MASK As UInteger = BipedSlots.RegionMask(BipedSlots.BipedRegion.Under)
        Dim A_MASK As UInteger = BipedSlots.RegionMask(BipedSlots.BipedRegion.Over)
        Dim HEADWEAR As UInteger = BipedSlots.RegionMask(BipedSlots.BipedRegion.Headwear)

        ' ⛔ Un ATTACHMENT no declara slots (monta por socket), así que para decidir su CATEGORÍA DE
        ' DISPLAY se usa el BOD2 del ítem del que cuelga. Sin esto, un casco montado por OMOD —el minero,
        ' el headlamp— cae en `Other` y "Render headwear" no lo alcanza: medido, 10 NPC de Fallout.
        ' ⛔ Esto NO le da slots: `SlotMask` sigue en 0 y el chunk sigue fuera de la tabla de bipeds.
        Dim slot = If(candidate.Kind = MainForm.MeshCandidateKind.Attachment,
                      candidate.MountOwnerSlotMask, candidate.SlotMask)
        Dim touchesBody = (slot And BODY_MASK) <> 0UI
        Dim touchesU = (slot And U_MASK) <> 0UI
        Dim touchesA = (slot And A_MASK) <> 0UI
        Dim touchesHand = (slot And HAND_MASK) <> 0UI
        Dim touchesHeadwear = (slot And HEADWEAR) <> 0UI
        Dim touchesBodyParts = touchesBody OrElse touchesU OrElse touchesA OrElse touchesHand
        ' what a piece of the actor puts on is the actor, no garment of its outfit: over its skin it is its skin, with the skin's box; else it has no box, as a robot's legs
        If candidate.PutOnByPiece Then Return If(candidate.OverTheSkin, MainForm.ShapeRenderCategory.BodySkin, MainForm.ShapeRenderCategory.Other)

        ' Headwear: Kind=Outfit con bits exclusivos cabeza/cara/CUELLO (HairTop/HairLong/FaceGenHead/
        ' Headband/Eyes/Beard/Mouth/Neck) y SIN tocar bits del cuerpo. Las prendas de cuello (slot 50,
        ' ej. goggles colgados al cuello) DEBEN ocultarse con "Render headwear" — por eso Neck está en
        ' BipedSlots.HEADWEAR_MASK. Si toca bits cuerpo + cabeza
        ' (raro, ej. casco-cuello combinado) gana la categoría de cuerpo — el toggle headwear no
        ' debería desaparecer una pieza que también cubre torso. Evaluar antes que las otras
        ' porque las otras no chequean bits 16-19 que algunos headwear (Headband) usan en exclusiva.
        ' Vale para un ítem equipado y para un chunk que cuelga de uno: en los dos casos `slot` son los
        ' slots del ítem. Un chunk sin ítem (robot, criatura) trae 0 y no entra acá.
        If touchesHeadwear AndAlso Not touchesBodyParts AndAlso
           (candidate.Kind = MainForm.MeshCandidateKind.Outfit OrElse
            candidate.Kind = MainForm.MeshCandidateKind.Attachment) Then Return MainForm.ShapeRenderCategory.Headwear
        ' Body skin desnudo: Kind=Skin con BODY (cubre torso+piernas+pies en FO4 — no hay slot feet).
        If touchesBody AndAlso candidate.Kind = MainForm.MeshCandidateKind.Skin Then Return MainForm.ShapeRenderCategory.BodySkin
        ' Naked hands: Skin con bits hand y sin BODY.
        If touchesHand AndAlso candidate.Kind = MainForm.MeshCandidateKind.Skin Then Return MainForm.ShapeRenderCategory.NakedHands
        ' Underarmor outfit: Kind=Outfit con BODY o [U] (AAClothesCait, fatigues, etc.).
        If (touchesBody OrElse touchesU) AndAlso candidate.Kind = MainForm.MeshCandidateKind.Outfit Then Return MainForm.ShapeRenderCategory.Underarmor
        ' Glove de outfit: Outfit con bits hand sin BODY/[U].
        If touchesHand AndAlso candidate.Kind = MainForm.MeshCandidateKind.Outfit Then Return MainForm.ShapeRenderCategory.GloveOutfit
        ' [A] puro: declara algún bit [A] sin BODY/[U].
        If touchesA Then Return MainForm.ShapeRenderCategory.ArmorOver
        ' Pipboy (slot 60 / 0x40000000) — accesorio de antebrazo izq. que el engine vanilla
        ' monta hardcoded en el player. Como NPC outfit puede aparecer y debe respetar el toggle
        ' "Render armor". No declara bits [A], por eso lo agrupamos acá explícito. FO4-ONLY: en SSE
        ' slot 60 es un slot modular genérico (sin nombre asignado en el esquema), no un Pipboy →
        ' no forzar ArmorOver.
        If (Config_App.Current Is Nothing OrElse Config_App.Current.Game <> Config_App.Game_Enum.Skyrim) _
           AndAlso (slot And BipedSlots.SlotBitPipboy) <> 0UI AndAlso candidate.Kind = MainForm.MeshCandidateKind.Outfit Then Return MainForm.ShapeRenderCategory.ArmorOver
        ' SSE — ACCESORIOS Y MOD-SLOTS → categoría ArmorOver, que en Skyrim el toggle rotula
        ' "Render accessories" (RenderToggleLabels). Skyrim NO tiene capa [U]/[A]: el eje real es
        ' "lo que viste" (cuerpo/manos → Underarmor/GloveOutfit, arriba) vs "lo que cuelga": anillo (36),
        ' escudo (39, rígido al antebrazo vía Prn='SHIELD'/NpcMountingResolver.ApplyWholeMount), cola (40) y los
        ' slots modulares sin nombre asignado (44-49 / 52-61: capas, mochilas, SOS…).
        ' Ninguno ocluye piel.
        ' El amuleto (35) NO cae acá: está en la región Headwear (BipedSlots) y lo agarra la regla de
        ' headwear de más arriba, igual que las prendas de cuello de FO4.
        ' Condición: Outfit que no toca NINGÚN bit de cuerpo/manos/headwear pero sí declara algún slot.
        If Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim _
           AndAlso candidate.Kind = MainForm.MeshCandidateKind.Outfit _
           AndAlso Not touchesBodyParts AndAlso Not touchesHeadwear AndAlso slot <> 0UI Then Return MainForm.ShapeRenderCategory.ArmorOver
        ' Resto (accessories 16+ raros, shapes sin slot, etc.).
        Return MainForm.ShapeRenderCategory.Other
    End Function

    ''' <summary>⭐ UNA sede para lo que la tabla de dueños lee de una shape de piel o de worn item: la
    ''' identidad (ARMA, ARMO), las dos máscaras, la prioridad DNAM gender-resuelta —en SSE desempata quién
    ''' POSEE un slot compartido— y el NAM2. La llaman la carga normal (LoadNifShapes) y el camino rápido de
    ''' cambio de piel (NpcSkinLivePreview), que antes sólo reescribía ShapeCandidate y dejaba la tabla
    ''' armándose con la piel VIEJA. No toca nada de otro Kind.</summary>
    Friend Shared Sub RegistrarAdjuntoDeBiped(result As MainForm.PreviewResolutionResult,
                                               shape As IRenderableShape, candidate As MainForm.MeshCandidate)
        If result Is Nothing OrElse shape Is Nothing OrElse candidate Is Nothing Then Return
        If Not EsAdjuntoDeBiped(candidate.Kind) Then Return
        result.ShapeArmaAddonFormID(shape) = candidate.ArmorAddonFormID
        result.ShapeArmoFormID(shape) = candidate.SourceFormID
        result.ShapeArmaOwnSlots(shape) = candidate.ArmaOwnSlotMask
        result.ShapeArmoOwnSlots(shape) = candidate.ArmoOwnSlotMask
        result.ShapeArmaSwapDePiel(shape) = candidate.ArmaTieneSwapDePielMasculina
        result.ShapePriority(shape) = candidate.Priority
    End Sub

    Private Sub LoadNifShapes(candidate As MainForm.MeshCandidate, state As MainForm.NPCVisualState, result As MainForm.PreviewResolutionResult)
        Dim dictKey = NameUtils.NormalizeDictionaryKeyWithMeshesPrefix(candidate.DictKey)
        If dictKey = "" Then Return

        Dim bytes = MeshPathHelpers.TryLoadMeshBytes(dictKey)
        If bytes Is Nothing Then Return

        Try
            ' Parse a fresh NIF per candidate. Multi-instance robot chunks (Mr Handy 3 arms,
            ' 3 eyes) point to the same DictKey but each render-instance must own its own
            ' NIF + IRenderableShape so per-shape mutations (sculpt, morph, GPU upload) don't
            ' bleed across instances.
            Dim nif As New Nifcontent_Class_Manolo()
            nif.Load_Manolo(bytes)
            ' S5 X16: the preview's notice lists the shapes the loader leaves out of every loaded NIF, also one that gives no shape.
            result.SourceNifs.Add(nif)
            If EsAdjuntoDeBiped(candidate.Kind) Then
                candidate.ModelWithoutShapes = True                     ' until its shapes are in (the end of this load)
                result.AttachedCandidates.Add(candidate)
            End If
            ' The candidate<->NIF link (the exact instance) for the paths that need it downstream: an Object Template piece and the worn
            ' ARMA model its ARMO's pieces hang on (pre-S7 paso 4: the actor's tree, NpcMountingResolver.ColgarPorElArbolDelActor; that
            ' model can have no geometry, as the power armor's ArmorPA*.nif), and the Pip-Boy's synthetic skin.
            Dim modeloConPiezas = candidate.Kind <> MainForm.MeshCandidateKind.Attachment AndAlso candidate.ArmorAddonFormID <> 0UI AndAlso
                                  candidate.OmodResolution IsNot Nothing AndAlso candidate.OmodResolution.IncludedOmods.Any(Function(o) o IsNot Nothing AndAlso Not String.IsNullOrEmpty(o.ModelFileName))
            nif.IsActorEffect = candidate.Kind = MainForm.MeshCandidateKind.ArtObject
            If nif.IsActorEffect Then nif.PutOnAnActor = True          ' an effect with only particles has no shape to write it from (NpcRenderHost)
            If nif.IsActorEffect AndAlso candidate.EffectOwners Is Nothing Then nif.RaceAttachKeywords = PalabrasClaveDe(state)
            If Not nif.IsActorEffect Then nif.ActorShader = result.ActorShader      ' an art object is hung after: the walk that puts the shader on (0x14026C600) does not meet it
            If candidate.ChunkOmodFormID <> 0UI OrElse modeloConPiezas OrElse candidate.SlotMask = BipedSlots.SlotBitPipboy OrElse nif.IsActorEffect Then
                result.CandidateNif(candidate) = nif
            End If

            Dim shapes = NifRenderableShape.FromNif(nif, dictKey)
            ' Ola 7b: the path the game puts this candidate's NIF through (GameAttachLaw): an OMOD chunk by connect point (0x1404350D0 ->
            ' 0x14186EF40), a head part through FaceGen, the ARMA model of a worn ARMO (Skin / Outfit) through the BipedAnim (0x140359BA0 ->
            ' 0x14035DC20 -> 0x14035E960).
            Dim attach = If(nif.IsActorEffect, GameAttachKind.ArtObject,                          ' hung whole or child by child from the actor (ArtObjectLaw), not by the biped
                            If(candidate.ChunkOmodFormID <> 0UI OrElse candidate.Kind = MainForm.MeshCandidateKind.Attachment, GameAttachKind.ConnectPoint,
                               If(candidate.Kind = MainForm.MeshCandidateKind.HeadPart, GameAttachKind.HeadPart, GameAttachKind.BipedWorn)))
            nif.HungByConnectPoint = (attach = GameAttachKind.ConnectPoint)      ' the same fact, for the law that reads only the NIF (its own behavior graph)
            ' Ola SSE S6 3.5b (adenda del paso V, V10): a worn piece of Skyrim SE carries the byte [args+9] the biped loads its model with
            ' (0x140218E50; GameAttachLaw.SseWornDynamicLoad: the ARMA model's byte +0x23, 0 for every ARMA, OR the ARMO is the default object
            ' "Verlet Cape"); Nothing outside a worn piece (IRenderableShape.EngineDynamicLoad). S6 audit r1 au-06: decided by the game of the NIF
            ' (NifSceneVisibility.TracedEngine, the one owner of P-r2-2 that EngineLoadedGeometry and VertexCountWithoutArrayCrashes read), not by
            ' the session's - a NIF Skyrim SE's loader reads gets its byte in any session (from the session's records: an ARMA model's byte is the
            ' ctor's 0, and Verlet Cape is Skyrim SE's default object key, absent from Fallout 4's DOBJ)
            Dim cargaDinamica As Boolean? = Nothing
            If attach = GameAttachKind.BipedWorn AndAlso NifSceneVisibility.TracedEngine(nif) = True AndAlso _ctx.PluginManager IsNot Nothing Then
                cargaDinamica = GameAttachLaw.SseWornDynamicLoad(_ctx.PluginManager, candidate.SourceFormID)
            End If
            For Each sh In shapes
                sh.GameAttach = attach
                sh.EngineDynamicLoad = cargaDinamica
            Next
            Dim logEnabled = Logger.Enabled

            ' De-dup de skin en SSE por pertenencia BOD2 (regla record-faithful, NO réplica del motor): una
            ' ARMA de piel desnuda renderiza sólo las shapes cuya partición cae dentro del slot que declara su
            ' PROPIO BOD2. Una shape enteramente fuera de él es reutilización de asset — ya la aporta la ARMA
            ' dedicada a ese slot, o la cabeza FaceGen — y se descarta.
            ' Existe porque algunas mallas de piel vanilla son bundles all-in-one: la de pies de niño trae
            ' además cuerpo, manos y cabeza, y el override de skin-TXST terminaba pintando la textura de los
            ' pies sobre esa cabeza, haciendo z-fighting con la FaceGen.
            ' EL GATE Kind=Skin ES ESENCIAL: "partición fuera del BOD2" es común y LEGÍTIMO en ropa y
            ' armadura (botas con geometría de pierna, etc.), así que aplicar la regla ahí descartaría shapes
            ' válidas. Además es SSE-only y nunca descarta si el mesh no se puede leer (keep-on-doubt).
            Const EnableSseSkinPartitionDedup As Boolean = True
            If EnableSseSkinPartitionDedup AndAlso Config_App.Current IsNot Nothing _
               AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim _
               AndAlso candidate IsNot Nothing AndAlso candidate.Kind = MainForm.MeshCandidateKind.Skin _
               AndAlso candidate.ArmaOwnSlotMask <> 0UI Then
                ' Key on the ARMA's OWN footprint (ArmaOwnSlotMask), NOT candidate.SlotMask — the latter is
                ' OR'd with the owning ARMO's head-occlusion bits (SkinNaked declares slot 30), which would
                ' credit a Feet(37) candidate slot 30 and wrongly KEEP childfeet's EyesChild (partition 30).
                Dim armaSlots As New HashSet(Of Integer)
                For bit = 0 To 31
                    If (candidate.ArmaOwnSlotMask And (1UI << bit)) <> 0UI Then armaSlots.Add(30 + bit)
                Next
                Dim kept As New List(Of NifRenderableShape)
                For Each sh In shapes
                    Dim parts As New List(Of Integer)
                    Try
                        Dim shp = sh.NifShape
                        Dim sir = If(shp IsNot Nothing, shp.SkinInstanceRef, Nothing)
                        If sir IsNot Nothing AndAlso sir.Index >= 0 Then
                            Dim dism = TryCast(nif.GetBlock(sir), NiflySharp.Blocks.BSDismemberSkinInstance)   ' a link to no block of the file: no skin
                            If dism IsNot Nothing AndAlso dism.Partitions IsNot Nothing Then
                                For Each p In dism.Partitions
                                    ' Ley del plegado: BipedSlots.FoldPartitionBodyPart (una sola sede).
                                    ' ACÁ NO SE FILTRA [30,61], y NO es un olvido: abajo `parts.Count = 0`
                                    ' significa "no clasificable ⇒ conservar la shape". Filtrar convertiría
                                    ' una malla con todas sus particiones fuera de rango de DESCARTADA a
                                    ' RENDERIZADA. Ver la doc de FoldPartitionBodyPart.
                                    parts.Add(BipedSlots.FoldPartitionBodyPart(CInt(p.BodyPart)))
                                Next
                            End If
                        End If
                    Catch
                        ' Unreadable dismember → treat as no partitions (keep the shape; never drop on error).
                    End Try
                    ' Keep if the shape has no dismember (can't classify → don't drop) or ANY partition is a slot this ARMA owns.
                    Dim keep As Boolean = (parts.Count = 0) OrElse parts.Any(Function(pp) armaSlots.Contains(pp))
                    If keep Then
                        kept.Add(sh)
                    ElseIf Logger.Enabled Then
                        Dim shN = sh.ShapeName
                        Dim pj = String.Join(",", parts)
                        Dim sj = String.Join(",", armaSlots)
                        Logger.LogLazy(Function() $"[SSE-SKIN-DEDUP] drop shape='{shN}' parts=[{pj}] not in ARMA own-slots [{sj}] (bundled out-of-slot geometry, provided by the dedicated ARMA / FaceGen head).")
                    End If
                Next
                shapes = kept
            End If

            ' pre-S7 F1-H0 / paso 4: an Object Template piece keeps its file's names; the actor's tree renames its clone as the engine
            ' (FO4 0x141870570 -> 0x14186F170: every node, not only the skin's) and hands the skin its nodes
            ' (NpcMountingResolver.ColgarPorElArbolDelActor).

            If logEnabled Then
                Dim candFidLog = candidate.SourceFormID
                Dim chunkOmodLog = candidate.ChunkOmodFormID
                Dim dkLog = dictKey
                Dim shapesCountLog = shapes.Count
                Dim nifHashLog = nif.GetHashCode()
                Logger.LogLazy(Function() $"[LOAD-NIF] candFid=0x{candFidLog:X8} chunkOmod=0x{chunkOmodLog:X8} dictKey='{dkLog}' shapes={shapesCountLog} nifHash={nifHashLog}")
            End If

            ' [PIPBOY-DIAG] Para candidates con bit Pipboy (slot 60 / 0x40000000), dump per-shape
            ' IsSkinned + lista de BSConnectPoint::Parents del NIF. Si IsSkinned=False y hay un
            ' parent socket (típicamente "P-PipBoy" en LArm_skin del esqueleto), el render debería
            ' anclar el mesh a ese socket; si IsSkinned=True y la pose del actor es la default,
            ' el mesh debería seguir al bone correspondiente. "Pipboy en el suelo" puede ser:
            '   a) no skinned + sin parent socket → mesh queda en world-origin de su NIF.
            '   b) skinned a bones que el esqueleto del actor no tiene → SSBO bone matrices
            '      colapsan al origin.
            '   c) socket declarado pero el chunk-mount resolver no lo aplica (sólo lo hace para
            '      candidates con ChunkOmodFormID; outfits regulares no pasan por mount-resolver).
            If logEnabled AndAlso (candidate.SlotMask And BipedSlots.SlotBitPipboy) <> 0UI Then
                Dim dkLog = dictKey
                Dim shapesCountLog = shapes.Count
                Dim slotL = candidate.SlotMask.ToString("X8")
                Dim armoL = candidate.SourceFormID
                Dim armaL = candidate.ArmorAddonFormID
                Logger.LogLazy(Function() $"[PIPBOY-DIAG] candidate ARMO=0x{armoL:X8} ARMA=0x{armaL:X8} slot=0x{slotL} mesh='{dkLog}' shapes={shapesCountLog}")
                For Each sh In shapes
                    Dim shName = If(sh.ShapeName, "")
                    Dim isSk = sh.IsSkinned
                    Logger.LogLazy(Function() $"[PIPBOY-DIAG]   shape='{shName}' IsSkinned={isSk}")
                Next
                Try
                    Dim parents = BSConnectPointReader.ReadParents(nif)
                    If parents Is Nothing OrElse parents.Count = 0 Then
                        Logger.LogLazy(Function() "[PIPBOY-DIAG]   BSConnectPoint::Parents = (none declared in NIF)")
                    Else
                        For Each p In parents
                            Dim pn = p.Name
                            Dim parn = p.ParentBoneName
                            Dim pt = p.Translation
                            Logger.LogLazy(Function() $"[PIPBOY-DIAG]   ConnectPointParent name='{pn}' parentBone='{parn}' T=({pt.X:F3},{pt.Y:F3},{pt.Z:F3})")
                        Next
                    End If
                Catch ex As Exception
                    Dim msg = ex.Message
                    Logger.LogLazy(Function() $"[PIPBOY-DIAG]   BSConnectPoint::Parents READ EXCEPTION: {msg}")
                End Try
                Try
                    Dim children = BSConnectPointReader.ReadChildren(nif)
                    If children.PointNames Is Nothing OrElse children.PointNames.Count = 0 Then
                        Logger.LogLazy(Function() "[PIPBOY-DIAG]   BSConnectPoint::Children = (none declared in NIF)")
                    Else
                        Dim skFlag = children.Skinned
                        Dim pointsStr = String.Join(",", children.PointNames)
                        Logger.LogLazy(Function() $"[PIPBOY-DIAG]   ConnectPointChildren skinnedFlag={skFlag} points=[{pointsStr}]")
                    End If
                Catch ex As Exception
                    Dim msg = ex.Message
                    Logger.LogLazy(Function() $"[PIPBOY-DIAG]   BSConnectPoint::Children READ EXCEPTION: {msg}")
                End Try
            End If

            ' Diagnostic: dump the raw shader of every shape STRAIGHT FROM THE NIF, before any
            ' material copy or override runs. Lets us see whether the engine's _faceBones variant
            ' carries FaceTint shaders or genérico Default — answers the Ghoul question (why does
            ' TryApplyFaceTints find no FaceTint mesh after load).
            If logEnabled Then
                For Each shape In shapes
                    MaterialResolver.EnsureShapeMaterialResolved(shape)
                    Dim rawMatPath As String = ""
                    Dim rawAT As String = "?"
                    Dim rawATRef As String = "?"
                    Dim rawABM As String = "?"
                    Dim shapeMat = shape.ShapeMaterial
                    If shapeMat IsNot Nothing Then
                        rawMatPath = If(shapeMat.path, "")
                        If shapeMat.material IsNot Nothing Then
                            rawAT = shapeMat.material.AlphaTest.ToString()
                            rawATRef = shapeMat.material.AlphaTestRef.ToString()
                            rawABM = shapeMat.material.AlphaBlendMode.ToString()
                        End If
                    End If
                    Dim rawHasNiAlp As String = "?"
                    If shape.NifShape IsNot Nothing AndAlso shape.NifShape.AlphaPropertyRef IsNot Nothing Then
                        rawHasNiAlp = (shape.NifShape.AlphaPropertyRef.Index <> -1).ToString()
                    End If
                    Dim shapeNameLog = shape.ShapeName
                    Dim rawAtLog = rawAT
                    Dim rawAtRefLog = rawATRef
                    Dim rawAbmLog = rawABM
                    Dim rawHasNiAlpLog = rawHasNiAlp
                    Dim rawPathLog = rawMatPath
                    Logger.LogLazy(Function() $"[ALPHA-PRE] shape='{shapeNameLog}' path='{rawPathLog}' AT={rawAtLog} ATRef={rawAtRefLog} ABM={rawAbmLog} hasNiAlp={rawHasNiAlpLog}")
                Next
            End If

            _materialResolver.ApplyShapeMaterialOverrides(candidate, state, shapes)

            ' Diagnostic: dump the shader AFTER ApplyShapeMaterialOverrides. Pairing with the
            ' [NIF-LOAD-RAW] above lets us see if the pass mutated the shader type.
            If logEnabled Then
                For Each shape In shapes
                    Dim postPath As String = ""
                    Dim postAT As String = "?"
                    Dim postATRef As String = "?"
                    Dim postABM As String = "?"
                    Dim shapeMat2 = shape.ShapeMaterial
                    If shapeMat2 IsNot Nothing Then
                        postPath = If(shapeMat2.path, "")
                        If shapeMat2.material IsNot Nothing Then
                            postAT = shapeMat2.material.AlphaTest.ToString()
                            postATRef = shapeMat2.material.AlphaTestRef.ToString()
                            postABM = shapeMat2.material.AlphaBlendMode.ToString()
                        End If
                    End If
                    Dim postHasNiAlp As String = "?"
                    If shape.NifShape IsNot Nothing AndAlso shape.NifShape.AlphaPropertyRef IsNot Nothing Then
                        postHasNiAlp = (shape.NifShape.AlphaPropertyRef.Index <> -1).ToString()
                    End If
                    Dim shapeNameLog2 = shape.ShapeName
                    Dim postPathLog = postPath
                    Dim postAtLog = postAT
                    Dim postAtRefLog = postATRef
                    Dim postAbmLog = postABM
                    Dim postHasNiAlpLog = postHasNiAlp
                    Logger.LogLazy(Function() $"[ALPHA-POST] shape='{shapeNameLog2}' path='{postPathLog}' AT={postAtLog} ATRef={postAtRefLog} ABM={postAbmLog} hasNiAlp={postHasNiAlpLog}")
                Next
            End If

            ' Compute render category once per candidate (igual para todos sus shapes).
            Dim category As MainForm.ShapeRenderCategory = ClassifyShapeCategory(candidate)

            ' Track shape -> dict key for TRI lookup, plus explicit HDPT TRI paths if present.
            For Each shape In shapes
                result.MeshDictKeys(shape) = dictKey
                ' Camino head-bake: el `_faceBones` NO se dibuja, viaja como insumo por shape.
                If candidate.FaceBonesDictKey <> "" Then result.ShapeFaceBonesKeys(shape) = candidate.FaceBonesDictKey
                result.ShapeCategory(shape) = category
                result.ShapeKind(shape) = candidate.Kind
                ' Oclusion por slot equipado, per-segmento: se guardan los inputs que ApplyRenderToggleVisibility
                ' usa para reconstruir CoveredSlotsMask en cada render. Solo aportan los items vestidos
                ' (Kind=Outfit), con su propia mascara de slots + un group id; head parts y piel no guardan nada.
                ' El recompute deriva: mascara de head part = (OR de los slots de los items renderizados) AND
                ' HeadOcclusionMask (los slots de la region de cabeza que declara la RACE; el slot 33 NECK nunca
                ' esta, asi que la costura cabeza-cuerpo no se rompe); mascara de
                ' item = OR de los slots de los OTROS grupos renderizados (el group id excluye las shapes
                ' propias, asi el slot 60 del Pipboy sigue tapando el antebrazo del outfit).
                ' Recomputar desde el subconjunto renderizado -y no hornear una mascara estatica aca- es lo que
                ' permite que un toggle que esconde un item destape sus segmentos.
                ' El PartType EFECTIVO del head-part: el render se lo pasa a HeadPartChannelMask para
                ' pedir la máscara de SU canal en vez de la unión plana de los tres (el motor aplica A, B y
                ' C por separado y a tipos distintos — ver HeadPartChannelMask).
                If candidate.Kind = MainForm.MeshCandidateKind.HeadPart Then
                    result.ShapeHeadPartType(shape) = candidate.HeadPartType
                End If
                ' ⭐ La PIEL también es dueña de biped slots. En el motor el ARMA de la piel se adjunta como
                ' cualquier worn item y llena `entry+0x20` de cada slot que gana (writer 0x140218AE0), así que
                ' la fase 1 (0x14021DAE0) ve un dueño en esos slots. Sin esto, un slot que SÓLO posee la piel
                ' queda sin dueño y la app muestra particiones que el motor oculta — medido: NakedTorso
                ' (00000D67) declara BOD2 0x174 = {32,34,35,36,38} y FineBoots01AA_UBE declara sólo el 37 pero
                ' su NIF trae particiones {37,38}; el motor oculta la 38 porque la posee MaleBody_1.NIF.
                ' ⛔ ShapeOwnSlots es EXCLUSIVO de Kind=Outfit: lo que se lleva puesto, sin la piel.
                RegistrarAdjuntoDeBiped(result, shape, candidate)
                If candidate.Kind = MainForm.MeshCandidateKind.Outfit Then result.ShapeOwnSlots(shape) = candidate.SlotMask
                result.ShapeUsesBodyTexture(shape) = candidate.UsesBodyTexture
                ' HDPT type=7 Meatcaps (CK enum 7=Meatcaps, ver comment en
                ' CollectHeadPartCandidate). Confirmed por estar en enum oficial de Bethesda;
                ' mismo nivel de certeza que BSDismemberBodyPartType SECTIONCAP/TORSOCAP. La
                ' clasificación por geometría (ClassifyShapeMeatcap) corre después en el loop
                ' de renderData.Shapes y puede sobreescribir esto si la shape ALSO tiene sub-
                ' segments meatcap — no es un problema porque ambos se gobiernan por el mismo
                ' toggle, solo cambia el log.
                If candidate.Hide Then
                    result.ShapeMeatcap(shape) = MainForm.MeatcapClassification.Confirmed
                End If
                If candidate.Kind = MainForm.MeshCandidateKind.HeadPart Then
                    If Not String.IsNullOrEmpty(candidate.ChargenMorphTriPath) Then
                        result.ShapeChargenTriPaths(shape) = candidate.ChargenMorphTriPath
                    End If
                    If Not String.IsNullOrEmpty(candidate.RaceMorphTriPath) Then
                        result.ShapeRaceMorphTriPaths(shape) = candidate.RaceMorphTriPath
                    End If
                    If Not String.IsNullOrEmpty(candidate.MeshMorphTriPath) Then
                        result.ShapeMeshMorphTriPaths(shape) = candidate.MeshMorphTriPath
                    End If
                End If
            Next

            result.Shapes.AddRange(shapes)
            candidate.ModelWithoutShapes = shapes.Count = 0
            For Each sh In shapes
                If sh IsNot Nothing Then result.ShapeCandidate(sh) = candidate
            Next
        Catch ex As Exception
            ' ESTE Try ABARCA ~470 LÍNEAS Y SU ÚLTIMA SENTENCIA ES LA PUBLICACIÓN. Cualquier excepción
            ' en el medio deja el candidato con CERO shapes, que es indistinguible de "esta pieza no tiene
            ' malla" — el NPC se hornea sin la pieza y nadie se entera. Este mismo archivo ya loguea esta
            ' clase de fallo en otros dos sitios; acá faltaba.
            ' El ToString va con su propia red: esto corre DENTRO de un Catch de un metodo cuyo diseño
            ' entero es tragar y seguir. Una excepcion acá escaparia de ese contrato.
            Dim nm As String
            Try : nm = If(candidate Is Nothing, "<nothing>", candidate.ToString()) : Catch : nm = "<?>" : End Try
            Dim m = ex.GetType().Name & ": " & ex.Message
            Logger.LogLazy(Function() $"[MESH-COLLECT] el candidato '{nm}' quedó SIN shapes por una excepción: {m}")
        End Try
    End Sub

End Class
