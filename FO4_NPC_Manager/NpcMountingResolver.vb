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

''' <summary>Phase 2 of the MainForm split (MeshCollection/Mounting - Increment 1): MOUNTING. The actor's tree (pre-S7 F1-H0 / paso 4,
''' ConnectPointTreeLaw: the Object Template's pieces of the NPC and of its worn ARMO hung by their connect points as the engine does) put on
''' the live SkeletonInstance through its Mount layer, the No Anim Sync of each bone, the whole worn models (GameAttachLaw.MountWhole) and
''' the Pip-Boy's synthetic skin. Pure data + NiflySharp parsing - NO WinForms controls, NO GL/host execution (it runs on the render
''' Task.Run; the orchestrator RenderCurrentStateAsync stays in MainForm and CALLS these). DI: NpcRenderContext (PluginManager + parse
''' caches). Shared nested types (MeshCandidate, PreviewResolutionResult, NPCVisualState, MountDesiredWorldEntry) stay nested in MainForm
''' and are referenced as MainForm.&lt;T&gt;. See 61-perf-mainform-split.</summary>
Friend NotInheritable Class NpcMountingResolver
    Private ReadOnly _ctx As NpcRenderContext

    Public Sub New(ctx As NpcRenderContext)
        _ctx = ctx
    End Sub

    ''' <summary>Hierarchy depth de un bone en actor.skel — cuenta cuántos parents tiene hasta el root. Ordena el plan de mount
    ''' padre-primero (ApplyMountPlanForActor): si un hijo se aplica antes que su padre, el override posterior del padre lo corre
    ''' (cascade drift). En depth-order cada hijo se escribe contra el world del padre ya final.</summary>
    Private Function GetBoneHierarchyDepth(hb As HierarchiBone_class) As Integer
        If hb Is Nothing Then Return 0
        Dim depth As Integer = 0
        Dim current = hb
        Dim safety As Integer = 0
        While current.Parent IsNot Nothing AndAlso safety < 200
            depth += 1
            current = current.Parent
            safety += 1
        End While
        Return depth
    End Function

    ''' <summary>Override actor bone world position to match <paramref name="desiredWorld"/>
    ''' (donde el árbol del actor pone el bone) escribiendo <c>MountDeltaTransform</c> sin mutar el
    ''' bind original. Children del bone cascadean automáticamente via parent chain.
    ''' Matemática: <c>newLocal = inv(parent.OriginalGetGlobalTransform) × desiredWorld</c>;
    ''' <c>MountDelta = inv(OrigL) × newLocal</c>. La ANIMACIÓN no pelea con esto:
    ''' <c>local = M × L_anim</c> con <c>M = (O×Mount) × inv(clipBase)</c>, y HkxPoseImportSession
    ''' mide del propio clip su frame de autoría (clips autoreados sobre el rig → M=Mount, el mount
    ''' persiste al animar; clips autoreados sobre el ensamblado → M=I, el clip ya trae el mount).</summary>
    Private Sub OverrideActorBoneWorld(hb As HierarchiBone_class,
                                        desiredWorld As Transform_Class,
                                        contextLabel As String)
        If hb Is Nothing OrElse desiredWorld Is Nothing Then Return
        Dim currentWorld = hb.OriginalGetGlobalTransform
        Dim cT = currentWorld.Translation, dT = desiredWorld.Translation
        Dim diff = Math.Sqrt((cT.X - dT.X) ^ 2 + (cT.Y - dT.Y) ^ 2 + (cT.Z - dT.Z) ^ 2)
        Dim parentWorld As Transform_Class
        If hb.Parent IsNot Nothing Then
            parentWorld = hb.Parent.OriginalGetGlobalTransform
        Else
            parentWorld = New Transform_Class()
        End If
        Dim newLocal = parentWorld.Inverse().ComposeTransforms(desiredWorld)
        Dim newMountDelta = hb.OriginalLocaLTransform.Inverse().ComposeTransforms(newLocal)
        ' Un hueso ya montado por un render previo (hb.MountDeltaTransform) se reescribe: es la re-aplicación por pose/re-render.
        hb.MountDeltaTransform = newMountDelta
        Dim bnL = hb.BoneName, ctxL = contextLabel, ctL = cT, dL = dT, diL = diff, mdT = newMountDelta.Translation
        Logger.LogLazy(Function() $"[MOUNTDELTA-WRITE] bone='{bnL}' ctx='{ctxL}' was.world.T=({ctL.X:F3},{ctL.Y:F3},{ctL.Z:F3}) → wants.world.T=({dL.X:F3},{dL.Y:F3},{dL.Z:F3}) diff={diL:F3} MountDelta.T=({mdT.X:F3},{mdT.Y:F3},{mdT.Z:F3})")
    End Sub

    ''' <summary>[NO-ANIM-SYNC] The No-Anim-Sync mask of every live bone (NoAnimSyncMask, read by the pose session through
    ''' NodoConservado): the bits of the BOUND node, with pieces or without (pre-S7 paso 5, 5.2, rev-02). The writer reads the flags of the
    ''' node the name binds to (FO4 0x1413998F0 with 0x1413994A0 -&gt; 0x1416C6510): the skeleton.nif's node (HierarchiBone_class.BanderasDelNif),
    ''' or the actor tree's node that binds the name (<see cref="MainForm.PreviewResolutionResult.NoAnimSyncDelArbol"/>). A skinned garment's
    ''' NiNode never enters the actor's 3D (AttachSkinnedObject 0x14035E960 detaches it, 0x14035ED4D..EDB5; 0x14035F890 swaps each skin bone
    ''' for the skeleton's node, 0x14035F915..93D; re\paso5\re_paso5.md 7.2): its bits never reach the writer, so the shapes' NIFs are not
    ''' read (in the S6 base they were, and the last shape won: 137 (race, bone) of Fallout 4 carried a No-Anim-Sync the game does not apply,
    ''' censos\c2_resumen_fo4.txt). Skyrim SE has none (NodoConservado.MascaraDelNodo).</summary>
    Private Sub PlumbNoAnimSyncMasks(inst As SkeletonInstance, renderData As MainForm.PreviewResolutionResult)
        If inst Is Nothing OrElse inst.SkeletonDictionary Is Nothing Then Return
        For Each hb In inst.SkeletonDictionary.Values
            If hb IsNot Nothing Then hb.NoAnimSyncMask = NodoConservado.MascaraDelNodo(hb.BanderasDelNif)
        Next
        If renderData Is Nothing OrElse renderData.NoAnimSyncDelArbol Is Nothing Then Return
        For Each kv In renderData.NoAnimSyncDelArbol
            Dim hbT As HierarchiBone_class = Nothing
            If inst.SkeletonDictionary.TryGetValue(kv.Key, hbT) AndAlso hbT IsNot Nothing Then hbT.NoAnimSyncMask = kv.Value
        Next
    End Sub

    ''' <summary>The Mount layer of <paramref name="inst"/> from the plan (renderData.MountDesiredWorlds, written by
    ''' <see cref="ColgarPorElArbolDelActor"/>: one entry per bone of a node of the actor's tree, with the game's rest), parent first
    ''' (OverrideActorBoneWorld computes the local against the parent's world as it is: a child applied before its parent would be moved by
    ''' the parent's cascade), and the No Anim Sync of every bone (PlumbNoAnimSyncMasks, independent of the mount). The initial render and
    ''' the pose-dirty refresh call it; an entry of another skeleton (TargetSkel: the base, not a per-ARMA clone) is skipped. The tree gives
    ''' one entry per key, so no bone has two.</summary>
    Friend Sub ApplyMountPlanForActor(inst As SkeletonInstance, renderData As MainForm.PreviewResolutionResult)
        If inst Is Nothing OrElse renderData Is Nothing Then Return
        PlumbNoAnimSyncMasks(inst, renderData)
        If renderData.MountDesiredWorlds Is Nothing OrElse renderData.MountDesiredWorlds.Count = 0 Then Return
        Dim skippedNoBone As Integer = 0
        Dim skippedScopeMismatch As Integer = 0
        Dim applyList As New List(Of (Entry As MainForm.MountDesiredWorldEntry, Bone As HierarchiBone_class, Depth As Integer))
        For Each entry In renderData.MountDesiredWorlds
            If entry Is Nothing OrElse String.IsNullOrEmpty(entry.BoneName) Then Continue For
            If entry.TargetSkel IsNot Nothing AndAlso entry.TargetSkel IsNot inst Then
                skippedScopeMismatch += 1
                Continue For
            End If
            Dim hb As HierarchiBone_class = Nothing
            If Not inst.SkeletonDictionary.TryGetValue(entry.BoneName, hb) OrElse hb Is Nothing Then
                skippedNoBone += 1
                Continue For
            End If
            applyList.Add((entry, hb, GetBoneHierarchyDepth(hb)))
        Next
        For Each item In applyList.OrderBy(Function(x) x.Depth)
            OverrideActorBoneWorld(item.Bone, item.Entry.DesiredWorld, item.Entry.ContextLabel & "-APPLY")
        Next
        Dim instBonesL = inst.SkeletonDictionary.Count, cacheL = renderData.MountDesiredWorlds.Count
        Dim writtenL = applyList.Count, skippedL = skippedNoBone, skippedScopeL = skippedScopeMismatch
        Logger.LogLazy(Function() $"[MOUNTDELTA-PREPASS] inst.bones={instBonesL} cache.entries={cacheL} written={writtenL} skipped(boneNotInDict)={skippedL} skipped(scopeMismatch)={skippedScopeL}")
    End Sub

    ''' <summary>pre-S7 F1-H0 / paso 4: an Object Template piece - an OMOD with a model, emitted by NpcMeshCollector.CollectOmodChunkCandidates
    ''' in the engine's list order (F1-H2): the NPC's (OmodResolutionFormType "NPC_") or a worn ARMO's ("ARMO"). Every piece hangs by the
    ''' actor's tree (propuesta_pre_s7.md §2.10.1, «Alcance»; user decision of 7-dec-2026 for the ARMO's).</summary>
    Friend Shared Function EsPiezaDelObjectTemplate(c As MainForm.MeshCandidate) As Boolean
        Return c IsNot Nothing AndAlso c.Kind = MainForm.MeshCandidateKind.Attachment AndAlso c.ChunkOmodFormID <> 0UI
    End Function

    ''' <summary>pre-S7 F1-H0 (propuesta_pre_s7.md §2.10.1, «Cómo la usa la app») and paso 4 (the ARMO, user decision of 7-dec-2026;
    ''' C:\RE-Tooling\docs\pre_s7_s7\re\paso4\re_armo_colgado.md): hangs the Object Template's pieces by the actor's tree (ConnectPointTreeLaw
    ''' over the skeleton.nif of <paramref name="inst"/>: the NPC's list from the actor's root, then one pass per worn ARMA of an ARMO with
    ''' pieces - the ARMA candidate loaded with the same OmodResolution, in the slot where it took the instance (MeshCandidate.RanuraDeLaInstancia, FO4 0x140359A90..B15; one pass per such ARMA, Q7d-2); the slots from 0
    ''' up) and puts the app's skeleton on it:
    ''' <list type="bullet">
    ''' <item>each node of the actor's tree, real or flattened (ObjetosDelActor), is a bone of the app: the one with its name when it is the
    ''' object that binds the name (FO4 0x1416C6510: a bone of the skeleton before the copy a piece brought), else a bone of its own with an internal key (a piece's root that took a point's name, a copy with a
    ''' repeated name); a bone the skeleton already has takes the game's parent, a new one hangs from it with the tree's local;</item>
    ''' <item>its rest is the game's: every bone of a node of the tree gets an entry of the mount plan with the node's rest world, the tree's
    ''' locals composed by EngineCompositor (ConnectPointTreeLaw.MundosDeReposo), which ApplyMountPlanForActor writes parent first
    ''' (OverrideActorBoneWorld); the Mount layer keeps the difference between the rig and that rest (propuesta_pre_s7.md §2.10.1, «Cómo la
    ''' usa la app»: «Su mundo de reposo es el del juego, compuesto con EngineCompositor sobre las locales de la salida. La capa Mount lo
    ''' guarda»; the user's rule of the bone layers, memory 24-robots-mounting). No bone of the tree is left out by a comparison of its own;</item>
    ''' <item>its No Anim Sync is the bits of that node (<see cref="MainForm.PreviewResolutionResult.NoAnimSyncDelArbol"/>);</item>
    ''' <item>a skin uses the nodes the tree left it (FO4 0x14186FBA0): each bone of its NIF takes the key of that node; a geometry without a
    ''' skin is drawn from the bone of its tree parent with its tree local (the synthetic anchor);</item>
    ''' <item>the shape's connect point mount (S5's world bound) is P and the point the tree hung the piece by;</item>
    ''' <item>a piece the tree leaves out of the actor (ConnectPointTreeLaw.Arbol.NoColgada; an ARMO piece with no worn ARMA of its ARMO) is
    ''' not drawn, with the notice that says which piece and why (GameAttachLaw.RecordConnectPointNotHung; user decision of 7-dec-2026, «Como
    ''' el juego»).</item>
    ''' </list></summary>
    Friend Sub ColgarPorElArbolDelActor(inst As SkeletonInstance, renderData As MainForm.PreviewResolutionResult, state As MainForm.NPCVisualState)
        If inst Is Nothing OrElse inst.Skeleton Is Nothing OrElse renderData Is Nothing Then Return
        Dim todas = renderData.CandidateNif.Keys.Where(Function(c) EsPiezaDelObjectTemplate(c)).OrderBy(Function(c) c.Order).ToList()
        Dim efectos = renderData.CandidateNif.Keys.Where(Function(c) c.Kind = MainForm.MeshCandidateKind.ArtObject).OrderBy(Function(c) c.Order).ToList()
        If todas.Count = 0 AndAlso efectos.Count = 0 Then Return
        If Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then
            ' Skyrim SE has no pieces and no flattened tree: the node by its name in the actor's 3D (0x1401F8565 -> 0x140FDDAC0), here its skeleton
            ColgarEfectos(efectos, renderData, inst, Function(destinos) destinos.Select(Function(d) If(inst.SkeletonDictionary.ContainsKey(d), d, Nothing)).ToList())
            Return
        End If
        Dim pieza = Function(c As MainForm.MeshCandidate) New ConnectPointTreeLaw.Pieza(renderData.CandidateNif(c), c.MountApIdx)
        ' the pieces in the law's order: the NPC's list, then each worn ARMA's, slot by slot
        Dim orden = todas.Where(Function(c) String.Equals(c.OmodResolutionFormType, "NPC_", StringComparison.Ordinal)).ToList()
        Dim delNpc = orden.Select(pieza).ToList()
        Dim pasadas As New List(Of (Pasada As ConnectPointTreeLaw.PasadaDeArmo, Piezas As List(Of MainForm.MeshCandidate)))
        Dim sinModelo As New List(Of MainForm.MeshCandidate)
        For Each grupo In todas.Where(Function(c) String.Equals(c.OmodResolutionFormType, "ARMO", StringComparison.Ordinal)).GroupBy(Function(c) c.OmodResolution)
            Dim piezas = grupo.ToList()
            ' the ARMA candidates of this ARMO the collector loaded (they share its OmodResolution); the ARMO's instance goes to the first slot
            ' its ARMA and the ARMO both cover (FO4 0x1403597E0: 0x140359A90..B15; the ARMA's own BGSBipedObjectForm, 0x140359B17..2D)
            Dim puestos = renderData.CandidateNif.Keys.
                Where(Function(a) a.Kind <> MainForm.MeshCandidateKind.Attachment AndAlso a.ArmorAddonFormID <> 0UI AndAlso a.OmodResolution Is grupo.Key).
                Select(Function(a) (Arma:=a, Ranura:=a.RanuraDeLaInstancia)).
                Where(Function(x) x.Ranura >= 0).
                OrderBy(Function(x) x.Ranura).ToList()
            If puestos.Count = 0 Then sinModelo.AddRange(piezas) : Continue For
            ' pre-S7 paso 7e (Q7d-2, user decision of 12-dic): the biped hangs the whole list once per worn ARMA that took the ARMO's instance,
            ' a new context and NEW CLONES each (re_armo_colgado.md §4; 0x14035A6C2 -> 0x14035F550 slot by slot): one pass per ARMA, each with
            ' the collector's set of pieces for it (MeshCandidate.PasadaDeArmaFormID: 0 = the first ARMA's)
            For i = 0 To puestos.Count - 1
                Dim pu = puestos(i)
                Dim armoFid = pu.Arma.SourceFormID
                Dim deEsta = piezas.Where(Function(c) If(i = 0, c.PasadaDeArmaFormID = 0UI, c.PasadaDeArmaFormID = pu.Arma.ArmorAddonFormID)).ToList()
                If deEsta.Count = 0 Then Continue For
                SeguirALaArma(deEsta, pu.Arma)
                pasadas.Add((New ConnectPointTreeLaw.PasadaDeArmo(pu.Ranura, renderData.CandidateNif(pu.Arma),
                                                                  ConnectPointTreeLaw.NombreDelBiped(pu.Arma.ArmorAddonFormID, SexoDelNombre(state), armoFid),
                                                                  deEsta.Select(pieza).ToList(), $"the worn model of ARMA {pu.Arma.ArmorAddonFormID:X8} (ARMO {armoFid:X8})"),
                             deEsta))
            Next
            ' a set whose ARMA is not among the loaded ones that hold the instance (InstanciasDelAttach emits a set only for those; its model
            ' not loaded): the biped hangs it nowhere
            sinModelo.AddRange(piezas.Where(Function(c) c.PasadaDeArmaFormID <> 0UI AndAlso Not puestos.Any(Function(x) x.Arma.ArmorAddonFormID = c.PasadaDeArmaFormID)))
        Next
        pasadas = pasadas.OrderBy(Function(x) x.Pasada.Ranura).ToList()          ' a stable order: the one the law walks
        For Each p In pasadas
            orden.AddRange(p.Piezas)
        Next
        ' the Root part's node: [biped+8] for the worn ARMA's passes and the NPC_'s flattened bone tree (ConnectPointTreeLaw.Aplanar,
        ' 0x140459606..62B), which runs for every NPC_; the one reading of it is the actor's assembly's (MainForm.PrepareSkeleton ->
        ' SkeletonInstance.NodoDelBiped, GameAttachLaw.NodoDelBipedDelActor; pre-S7 paso 8)
        Dim nodoRaiz = inst.NodoDelBiped
        Dim arbol = ConnectPointTreeLaw.Armar(inst.Skeleton, delNpc, pasadas.Select(Function(x) x.Pasada).ToList(), nodoRaiz)
        If todas.Count = 0 Then
            ' no piece: the skeleton stays as the actor's assembly left it, and the tree only answers where its art objects hang
            ColgarEfectos(efectos, renderData, inst, Function(destinos) HuesosDelArbol(arbol, destinos, Function(i) arbol.Nodos(i).Nombre))
            Return
        End If
        ' pre-S7 paso 5 (unit 25): the tree's root is the actor's 3D root, whose local the engine overwrites with the scene's (RaizDelActor)
        Dim localDelNifDeLaRaiz = arbol.Nodos(arbol.Raiz).Local
        arbol.Nodos(arbol.Raiz).Local = RaizDelActor.LocalEnLaVista()
        Dim alc = arbol.Alcanzables()
        Dim mundos = arbol.MundosDeReposo()
        Dim clave(arbol.Nodos.Count - 1) As String
        Dim nas As New Dictionary(Of String, Byte)(StringComparer.OrdinalIgnoreCase)
        For Each i In arbol.ObjetosDelActor()
            Dim n = arbol.Nodos(i)
            If Not n.EsNodo Then Continue For
            clave(i) = If(arbol.NodoQueLiga(n.Nombre) = i, n.Nombre, $"__cpt__{i}__{n.Nombre}")
            Dim padre As HierarchiBone_class = Nothing
            If i <> arbol.Raiz Then padre = inst.SkeletonDictionary(clave(arbol.PadreEnElActor(i)))
            Dim hb As HierarchiBone_class = Nothing
            If inst.SkeletonDictionary.TryGetValue(clave(i), hb) Then
                If hb.Parent IsNot padre Then Recolgar(inst, hb, padre)
            Else
                hb = New HierarchiBone_class With {.BoneName = clave(i), .Parent = padre, .OriginalLocaLTransform = n.Local}
                If padre Is Nothing Then inst.SkeletonStructure.Add(hb) Else padre.Childrens.Add(hb)
                inst.SkeletonDictionary(clave(i)) = hb
            End If
            ' pre-S7 paso 5 (NodoConservado): what the bound node keeps is the tree node's local, before any write
            hb.LocalDelNif = If(i = arbol.Raiz, localDelNifDeLaRaiz, n.Local)
            ' pre-S7 paso 10 (F1-3): the bone's world is its node's (the flattened tree copies a node entry's world, FO4 0x1416C7486; the same
            ' UpdateWorldOf of the block that arbol.MundosDeReposo composes the desired worlds with)
            hb.NodoDelMotor = n.Bloque
            hb.MarcarGiro()                              ' its parent's is written: the tree's order
            renderData.MountDesiredWorlds.Add(New MainForm.MountDesiredWorldEntry With {
                .BoneName = clave(i), .DesiredWorld = mundos(i), .ContextLabel = "ACTOR-TREE", .TargetSkel = inst})
            nas(clave(i)) = NodoConservado.MascaraDelNodo(n.Banderas)
        Next
        renderData.NoAnimSyncDelArbol = nas
        Dim formasDe = Function(c As MainForm.MeshCandidate) renderData.Shapes.Where(Function(s)
                                                                                         Dim x As MainForm.MeshCandidate = Nothing
                                                                                         Return renderData.ShapeCandidate.TryGetValue(s, x) AndAlso x Is c
                                                                                     End Function).ToList()
        Dim noColgadas = 0
        For k = 0 To orden.Count - 1
            Dim cand = orden(k)
            Dim causa = arbol.NoColgada(k, alc)
            Dim nif = renderData.CandidateNif(cand)
            Dim cpMount As ConnectPointMount = Nothing
            Dim p = arbol.PadreDePieza(k)
            If causa Is Nothing AndAlso p >= 0 AndAlso arbol.PuntoDePieza(k) IsNot Nothing Then
                cpMount = New ConnectPointMount(mundos(p), ConnectPointTreeLaw.LocalDelPunto(arbol.PuntoDePieza(k)), clave(p))
            End If
#If DEBUG Then
            ' CierreEnLoteNpcGate --mode capture [cp-npc-bound] directed mutant: the host does not pass the point (F7g's state).
            If NpcGateMutant.Activo("cp-mount-not-written") Then cpMount = Nothing
#End If
            If causa IsNot Nothing Then noColgadas += 1
            For Each shape In formasDe(cand)
                renderData.FormasDelArbol.Add(shape)
                renderData.ShapeCategory(shape) = NpcMeshCollector.ClassifyShapeCategory(cand)          ' by the ARMA it hangs from (SeguirALaArma)
                If causa IsNot Nothing Then
                    NoColgada(shape, cand, causa)
                    Continue For
                End If
                shape.ConnectPointMount = cpMount
                Dim g As Integer
                If shape.NifShape Is Nothing OrElse Not arbol.PorBloque(arbol.FuenteDePieza(k)).TryGetValue(DirectCast(shape.NifShape, NiAVObject), g) Then Continue For
                Dim huesos = arbol.Nodos(g).HuesosDeLaSkin
                If huesos IsNot Nothing Then
                    ' the skin's bones as the tree left them (FO4 0x14186FBA0): the app's skinning finds a bone by its name
                    Dim skin = nif.GetBlock(Of INiSkin)(shape.NifShape.SkinInstanceRef)
                    Dim refs = skin.Bones.Indices.ToArray()
                    For b = 0 To Math.Min(refs.Length, huesos.Length) - 1
                        Dim t = huesos(b)
                        If t < 0 OrElse clave(t) Is Nothing OrElse refs(b) < 0 OrElse refs(b) >= nif.Blocks.Count Then Continue For
                        Dim nodo = TryCast(nif.Blocks(refs(b)), NiNode)
                        If nodo IsNot Nothing AndAlso nodo.Name IsNot Nothing AndAlso nodo.Name.String <> clave(t) Then nodo.Name.String = clave(t)
                    Next
                ElseIf arbol.Nodos(g).Padre >= 0 AndAlso clave(arbol.Nodos(g).Padre) IsNot Nothing Then
                    Dim sobre = TryCast(shape, IRuntimeSkinOverride)
                    If sobre IsNot Nothing Then sobre.ApplySyntheticAnchorSkin(New NiNode With {.Name = New NiStringRef(clave(arbol.Nodos(g).Padre))}, arbol.Nodos(g).Local)
                End If
            Next
        Next
        ' an ARMO piece with no worn ARMA of its ARMO: the biped hangs an ARMO's list only from the 3D of an ARMA it put on (0x14035A6C2 runs
        ' in that ARMA's slot), so the game hangs it nowhere
        For Each cand In sinModelo
            noColgadas += 1
            For Each shape In formasDe(cand)
                renderData.FormasDelArbol.Add(shape)
                NoColgada(shape, cand, "the actor wears no model of its ARMO, and the biped hangs an ARMO's pieces only on the model it puts on")
            Next
        Next
        ColgarEfectos(efectos, renderData, inst, Function(destinos) HuesosDelArbol(arbol, destinos, Function(i) clave(i)))
        Dim nL = orden.Count + sinModelo.Count, pL = pasadas.Count, sL = noColgadas, aL = arbol.Nodos.Count
        Logger.LogLazy(Function() $"[ACTOR-TREE] pieces={nL} worn-model passes={pL} not-hung={sL} nodes={aL} :: {String.Join(" | ", arbol.Colgado)}")
    End Sub

    ''' <summary>The pieces an ARMO's Object Template hangs on <paramref name="arma"/> obey its box, not the whole garment's: a garment can have its hat as another ARMA, with another box (rev-143; the
    ''' same rule as NpcRenderHost.RanurasALaVista). The collector gave them the ARMO's BOD2, before the ARMA they hang from is known.</summary>
    Friend Shared Sub SeguirALaArma(piezas As IEnumerable(Of MainForm.MeshCandidate), arma As MainForm.MeshCandidate)
        For Each p In piezas : p.MountOwnerSlotMask = arma.SlotMask : Next
    End Sub

    ''' <summary>The actor's bones (<paramref name="claveDe"/>: the app's bone of an object of the tree) the names <paramref name="destinos"/> are in Fallout 4's finished tree, looked for without touching it
    ''' (ConnectPointTreeLaw.Arbol.ConsultarP); Nothing where no node has the name.</summary>
    Private Shared Function HuesosDelArbol(arbol As ConnectPointTreeLaw.Arbol, destinos As IEnumerable(Of String), claveDe As Func(Of Integer, String)) As List(Of String)
        Return arbol.ConsultarP(destinos).Select(Function(i) If(i >= 0 AndAlso arbol.Nodos(i).EsNodo, claveDe(i), Nothing)).ToList()
    End Function

    ''' <summary>The actor's art objects (ArtObjectLaw), hung after every piece: Fallout 4's, the biped creates them when each slot's model is on (0x14035A5C2..671) and hangs them once loaded
    ''' (0x140B90E11). <paramref name="huesosDe"/> gives the actor's bone of each name their nodes ask for, in the file's order. A name no node has, and an effect without a technique, hang from the actor's 3D
    ''' root (FO4 0x140327F67, 0x140325CC7..CFF; SSE 0x1401F857D, 0x1401F61F2..205).</summary>
    Private Shared Sub ColgarEfectos(efectos As List(Of MainForm.MeshCandidate), renderData As MainForm.PreviewResolutionResult, inst As SkeletonInstance,
                                     huesosDe As Func(Of IEnumerable(Of String), List(Of String)))
        If efectos.Count = 0 Then Return
        Dim nodos = efectos.Select(Function(c) ArtObjectLaw.HangsOf(renderData.CandidateNif(c)).Nodes).ToList()
        Dim hallados = huesosDe(nodos.SelectMany(Function(n) n).Select(Function(h) h.Target)), k = 0
        For e = 0 To efectos.Count - 1
            Dim cuelga As New List(Of (Node As NiAVObject, Anchor As String))
            For Each h In nodos(e)
                Dim hueso = hallados(k) : k += 1
                If hueso Is Nothing OrElse Not inst.SkeletonDictionary.ContainsKey(hueso) Then hueso = inst.NombreDeLaRaiz
                cuelga.Add((h.Node, hueso))
                Dim nL = h.Node.Name?.String, tL = h.Target, hL = hueso, cL = efectos(e).DictKey
                Logger.LogLazy(Function() $"[ART-OBJECT] '{cL}': '{nL}' ({tL}) -> '{hL}'")
            Next
            Dim nif = renderData.CandidateNif(efectos(e))
            For Each shape In renderData.Shapes.Where(Function(s) s IsNot Nothing AndAlso s.NifContent Is nif)
                GameAttachLaw.HangArtObject(shape, cuelga)
            Next
        Next
    End Sub

    ''' <summary>The sex in the biped's node name (ConnectPointTreeLaw.SexoDelNombre, re_pa_npc.md C.2): 0x1406539D0 follows [npc+0x270] to
    ''' the NPC a runtime copy was made from (0x140651470); the record NPC Manager shows is no runtime copy, so the last link is the NPC_
    ''' itself and its female bit is the state's (the app's reading of ACBS Female, [npc+0x70] &amp; 1). No state: no NPC_ (-1).</summary>
    Private Shared Function SexoDelNombre(state As MainForm.NPCVisualState) As Integer
        Return ConnectPointTreeLaw.SexoDelNombre(state IsNot Nothing, state IsNot Nothing AndAlso state.IsFemale)
    End Function

    ''' <summary>A piece the actor's tree leaves out of the actor: its shape is not drawn, with the notice naming the OMOD and the law's cause
    ''' (GameAttachLaw.RecordConnectPointNotHung, read by AttachNoticeOf when the mesh is built).</summary>
    Private Shared Sub NoColgada(shape As IRenderableShape, cand As MainForm.MeshCandidate, causa As String)
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode bones [cp-not-hung] directed mutant: the piece the tree does not hang drawn, with no notice
        If NpcGateMutant.Activo("cp-unhung-drawn") Then Return
#End If
        ' the resolution the piece comes from: a worn ARMO's (its own) or, for the NPC's pieces, the actor's instance (pre-S7 paso 7a)
        Dim omod = If(cand.OmodResolution, cand.ActorInstance)?.IncludedOmods?.FirstOrDefault(Function(o) o IsNot Nothing AndAlso o.FormID = cand.ChunkOmodFormID)
        GameAttachLaw.RecordConnectPointNotHung(shape, $"{If(omod?.EditorID, "")} ({cand.ChunkOmodFormID:X8})", causa)
    End Sub

    ''' <summary>The bone <paramref name="hb"/> under <paramref name="padre"/> (Nothing: a root of the skeleton), out of its former parent's
    ''' children (or the roots). Its Original layer stays (the Mount layer carries the difference, OverrideActorBoneWorld).</summary>
    Private Shared Sub Recolgar(inst As SkeletonInstance, hb As HierarchiBone_class, padre As HierarchiBone_class)
        If hb.Parent IsNot Nothing Then hb.Parent.Childrens.Remove(hb) Else inst.SkeletonStructure.Remove(hb)
        hb.Parent = padre
        If padre Is Nothing Then inst.SkeletonStructure.Add(hb) Else padre.Childrens.Add(hb)
    End Sub

    ''' <summary>Mount the standalone Pipboy ARMO mesh on the actor's pipboy bone via synthetic
    ''' skin. El ARMO Pipboy ships con NIF unskinned + sin BSConnectPoint::Children — engine
    ''' vanilla hardcoded mountea a un bone del actor cuyo nombre contiene "pipboy" (HumanRace
    ''' 369-bone expone "PipboyBone" + "PipboyBone_Offset"). Convención inalcanzable desde data
    ''' del record; la replicamos via synthetic skin + bone lookup dinámico.
    '''
    ''' Lookup target: case-insensitive contra el SkeletonDictionary del actor. Distintas razas
    ''' pueden traer otra convención de nombre (Ghoul, Child, Synth Race) o ninguna — NO
    ''' hardcodeamos "PipboyBone". Preferimos el match que NO termina en "_Offset" (es el bone
    ''' deformable, el _Offset es rest anchor; vanilla mountea al deformable).
    '''
    ''' Bind matrix: walking shape backing → parent → ... → root (exclusive); root.local se excluye porque
    ''' en vanilla Bethesda authora ahí la transform de "scene viewer" del CK, no parte del attach.
    '''
    ''' Gate: SOLO standalone Pipboy ARMO (slot==BipedSlots.SlotBitPipboy exacto, sólo bit 30). Outfits que
    ''' declaran bit Pipboy junto con otros bits (ej. ClothesVaultTecScientist slot=0x40000008
    ''' BODY+Pipboy) NO entran — son outfits regulares con sus propios shapes skinneados, el bit
    ''' Pipboy es declarativo de slot reserve, no garantiza pipboy mesh built-in. Check IsSkinned
    ''' per-shape adicional como defense-in-depth.
    '''
    ''' Si el actor skeleton no expone ningún bone "*pipboy*" → log warning + skip; el Pipboy
    ''' renderiza al origin igual que sin fix (no es regresión, sólo no-op).</summary>
    Friend Sub ApplyPipboySyntheticSkin(result As MainForm.PreviewResolutionResult, inst As SkeletonInstance)
        If result Is Nothing OrElse inst Is Nothing Then Return
        ' Pipboy (slot 60) es EXCLUSIVO de FO4. En Skyrim slot 60 es un slot modular genérico
        ' (sin nombre asignado en el esquema de biped-object flags), así que un ítem SSE con
        ' slot 60 NO debe recibir el fake-skin mount del Pipboy. Gate explícito FO4-only.
        If Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then Return

        Dim hasPipboyCandidate As Boolean = result.CandidateNif.Keys.Any(Function(c) c.SlotMask = BipedSlots.SlotBitPipboy)
        If Not hasPipboyCandidate Then Return

        ' Discover pipboy bone target del skeleton del actor (case-insensitive, sin hardcoding).
        Dim pipboyBoneName As String = Nothing
        Dim pipboyCandidates = inst.SkeletonDictionary.Keys.
            Where(Function(k) k.Contains("pipboy", StringComparison.OrdinalIgnoreCase)).
            ToList()
        If pipboyCandidates.Count > 0 Then
            Dim primary = pipboyCandidates.FirstOrDefault(Function(k) Not k.EndsWith("_Offset", StringComparison.OrdinalIgnoreCase))
            pipboyBoneName = If(primary, pipboyCandidates(0))
        End If
        If pipboyBoneName Is Nothing Then
            Logger.LogLazy(Function() "[PIPBOY-DIAG] FAKE-SKIN skip: no '*pipboy*' bone en actor skeleton — Pipboy renderiza al origin (raza sin chargen-bones?)")
            Return
        End If
        Dim boneNameL = pipboyBoneName
        Logger.LogLazy(Function() $"[PIPBOY-DIAG] FAKE-SKIN target bone resolved: '{boneNameL}'")

        For Each cand In result.CandidateNif.Keys
            If cand.SlotMask <> BipedSlots.SlotBitPipboy Then Continue For
            Dim pipboyNif As Nifcontent_Class_Manolo = Nothing
            If Not result.CandidateNif.TryGetValue(cand, pipboyNif) Then Continue For
            Dim rootNode = pipboyNif.GetRootNode()
            If rootNode Is Nothing Then Continue For

            ' Guard "no traen mounting": si el NIF declara BSConnectPoint::Children (mecanismo
            ' de socket-mounting via "C-X" → "P-X" match contra el actor skeleton), el modder
            ' quiso usar ese path — NO aplicar synthetic skin para no doblar el montaje.
            ' Vanilla Pipboy NIF no declara children (verificado en log: 0 children), así que
            ' este guard no dispara en data vanilla; es defensa contra mods custom.
            Try
                Dim childrenInfo = BSConnectPointReader.ReadChildren(pipboyNif)
                If childrenInfo.PointNames IsNot Nothing AndAlso childrenInfo.PointNames.Count > 0 Then
                    Dim candFidL = cand.SourceFormID
                    Dim ptsL = String.Join(",", childrenInfo.PointNames)
                    Logger.LogLazy(Function() $"[PIPBOY-DIAG] FAKE-SKIN skip cand=0x{candFidL:X8}: NIF declara BSConnectPoint::Children=[{ptsL}] — mod usa socket-mounting, no hardcoded bone attach")
                    Continue For
                End If
            Catch exChildren As Exception
                Dim msg = exChildren.Message
                Logger.LogLazy(Function() $"[PIPBOY-DIAG] FAKE-SKIN ReadChildren EXCEPTION: {msg} (proceediendo con synthetic skin)")
            End Try

            For Each shape In result.Shapes
                If shape.NifContent IsNot pipboyNif Then Continue For
                If shape.IsSkinned Then Continue For
                Dim asOverride = TryCast(shape, IRuntimeSkinOverride)
                If asOverride Is Nothing Then Continue For

                Try
                    ' pre-S7 paso 14c (F1-6; rv-36 table A rows 46, 47, the copy of MainForm's manual chain): the shape's world in the frame
                    ' of the NIF's root (the root's local not composed, as before), up the ENGINE's chain (NifLinkLaw: the last parent; one
                    ' Link per climb) and composed top-down by the NIF's game's UpdateWorldData (Transform_Class.GetGlobalTransformBelowRoot);
                    ' before: NiflySharp's first parent and the app's ComposeTransforms, bottom-up
                    Dim backing = shape.Geometry.BackingShape
                    Dim bindMatrix = Transform_Class.GetGlobalTransformBelowRoot(TryCast(backing, NiflySharp.Blocks.NiAVObject), pipboyNif)

                    Dim placeholder As New NiflySharp.Blocks.NiNode With {
                        .Name = New NiflySharp.NiStringRef(pipboyBoneName)
                    }
                    asOverride.ApplySyntheticAnchorSkin(placeholder, bindMatrix)

                    Dim shL = shape.ShapeName
                    Dim bT = bindMatrix.Translation
                    Logger.LogLazy(Function() $"[PIPBOY-DIAG] FAKE-SKIN shape='{shL}' anchor='{boneNameL}' bind.T=({bT.X:F3},{bT.Y:F3},{bT.Z:F3})")
                Catch ex As Exception
                    Dim shL = shape.ShapeName, exL = ex
                    Logger.LogLazy(Function() $"[PIPBOY-DIAG] FAKE-SKIN shape='{shL}' EXCEPTION: {exL.GetType().Name}: {exL.Message}")
                End Try
            Next
        Next
    End Sub

    ''' <summary>S5 F2 P2 (L2; out\s5f2\diseno_raiz\propuesta_raiz.md 5.1): the actor's whole models (a worn NIF the biped puts on whole:
    ''' GameAttachLaw.BipedAttachFate.Whole), each hung by the library's one seat, GameAttachLaw.MountWhole - under the skeleton node its
    ''' Prn names (Fallout 4: the first Prn of the clone's preorder; Skyrim SE: the root's own), under the actor's frame without it
    ''' (Fallout 4, Skyrim SE S6a), or not put on (Skyrim SE S6b / S6d-0, with its notice). Both games. The node is looked up in the actor's
    ''' skeleton by name, folding case like both games' pools (SkeletonInstance.SkeletonDictionary, OrdinalIgnoreCase).
    ''' The Pip-Boy's model (the standalone Pip-Boy ARMO, BipedSlots.SlotBitPipboy, Fallout 4 only) keeps its own anchor,
    ''' ApplyPipboySyntheticSkin, and its chain as today: user decision 19-nov-2026 (4), "Dejarlo como hoy".
    ''' Before P2 this was a Skyrim SE rule of the app (ApplyPrnRigidAttach): a hidden piece when the node was missing and a guard for a NIF
    ''' with BSConnectPoint::Children - neither is the biped's (0x14035D4F0, 0x14021F3B0).</summary>
    Friend Sub ApplyWholeMount(result As MainForm.PreviewResolutionResult, inst As SkeletonInstance)
        If result Is Nothing OrElse inst Is Nothing Then Return
        Dim pipboyNifs As New HashSet(Of Nifcontent_Class_Manolo)(ReferenceEqualityComparer.Instance)
        If Config_App.Current Is Nothing OrElse Config_App.Current.Game <> Config_App.Game_Enum.Skyrim Then
            For Each kv In result.CandidateNif
                If kv.Key.SlotMask = BipedSlots.SlotBitPipboy AndAlso kv.Value IsNot Nothing Then pipboyNifs.Add(kv.Value)
            Next
        End If
        Dim hasNode = Function(name As String) inst.SkeletonDictionary.ContainsKey(name)
        For Each shape In result.Shapes
            If shape Is Nothing OrElse shape.NifContent Is Nothing OrElse pipboyNifs.Contains(shape.NifContent) Then Continue For
            Dim r = GameAttachLaw.MountWhole(shape, hasNode, GameAttachLaw.AnclaDelBiped(inst))
            If r.HasValue Then
                Dim shL = shape.ShapeName, rL = r.Value
                Logger.LogLazy(Function() $"[WHOLE-MOUNT] shape='{shL}' Prn='{rL.Target}' -> {rL.Destination}")
            End If
        Next
    End Sub

End Class
