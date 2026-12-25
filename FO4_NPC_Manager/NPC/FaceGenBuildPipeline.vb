Imports FO4_Base_Library
Imports FO4_Base_Library.Canon.CanonInterpretacion
Imports NiflySharp
Imports NiflySharp.Blocks
Imports OpenTK.Mathematics
Imports System.Runtime.Intrinsics

''' <summary>Orquestador del bake offline de FaceGen de Fallout 4, COMO EL CREATION KIT (pre-S7 paso 12, F1-5; decisiones del usuario del
''' 2-dic C2 «Como el CK, trazandolo» y P4-b «float32 como el CK»; RE <c>C:\RE-Tooling\docs\pre_s7_s7\re\paso12\re_paso12.md</c>). Compone
''' los MISMOS bloques que usa el render en runtime (NpcRecordOverlay, FaceSkeletonResolver, FaceBonePoseBuilder, MorphEngine, las regiones
''' faciales de la raza) sin contexto GL ni NpcRenderHost.
''' <para>El bake del CK (<c>0x140AB3E80</c>) por forma: el modelo A es el <c>_faceBones</c> con los morphs de chargen y la pose FMRS; el
''' exportador <c>0x140AA8B40</c> aparea cada geometria del modelo B (el NIF plano) con la del A por dato y cantidad de vertices y llama a
''' <c>ApplyCustomizationRemap</c> <c>0x142B7E7F0</c>, que arma UNA paleta, la del origen (<c>0x142B7E854</c> -&gt; <c>0x142B81F90</c>), y
''' por vertice mezcla la posicion de origen con el registro de skin del origen y la paleta, y la devuelve con el registro del remap y la
''' MISMA paleta, invertida (<see cref="CkBakeVertex.VerticeDelHorneado"/>). Sede de la paleta y del vertice: <see cref="CkBakeVertex"/>.</para></summary>
Public Module FaceGenBuildPipeline

    ''' <summary>El modelo A del bake del CK listo para la paleta: el <c>_faceBones</c> con los morphs de chargen aplicados (in place) y los
    ''' esqueletos de cara y de cuerpo con la raiz de la referencia del CK (su Load3D, CK <c>0x140D7BF50</c>: la altura del NPC en la escala
    ''' de la raiz, <see cref="BakeState.EscalaDelActor"/>) y la pose FMRS en su capa Morph. El peso del cuerpo NO va a los esqueletos: entra por el arreglo de
    ''' escala de la skin (<see cref="BoneScaleArray.Construir"/>) en la paleta.</summary>
    Private NotInheritable Class ModeloDeOrigen
        Public FaceSkel As SkeletonInstance
        Public BodySkel As SkeletonInstance
        ''' <summary>pre-S7 paso 12f: the nodes of the scene (by name, without case, as the CK's lookup) the cloth instancing leaves in memory the
        ''' CK does not define, with the reason (<see cref="CrearLaTelaEnLaEscena"/>); a bone of the palette that is one of them or hangs from
        ''' one is not baked (<see cref="TelaNoDefinida"/>).</summary>
        Public NodosNoDefinidos As Dictionary(Of String, String)
        ''' <summary>pre-S7 paso 12g (rev12-09): not Nothing when nothing of the scene of model A is defined (a parent index of a cloth
        ''' hkaSkeleton outside [-1, n)): no shape of the NPC is baked.</summary>
        Public EscenaNoDefinida As String
        ''' <summary>The source's skins carry no weight scale array: a garment (<see cref="VerticesDeLaPrenda"/>).</summary>
        Public SinArregloDePeso As Boolean
    End Class

    ''' <summary>Arma el <see cref="ModeloDeOrigen"/> de una forma: aplica al <c>_faceBones</c> los morphs de chargen (in place: el NIF es un
    ''' clon fresco de este bake), carga los esqueletos de cara y de cuerpo y les aplica la pose FMRS. Muta <paramref name="facebonesShape"/>.</summary>
    Private Function PrepararModeloDeOrigen(state As BakeState,
                                            facebonesNif As Nifcontent_Class_Manolo,
                                            facebonesShape As INiShape,
                                            chargenTriPath As String,
                                            raceMorphTriPath As String) As ModeloDeOrigen
        ' 1) Los morphs de chargen del TRI sobre el arreglo de vertices del `_faceBones` (in place). Para una forma de Fallout 4 de media
        ' precision NiflySharp guarda la posicion como half (BSTriShape.SetVertexPositions: (Half), redondeo al par), que es lo que el CK lee en
        ' el remap (0x142B7E8E0..912) y lo que escribe su morph de cara (0x140ECDC50 -> 0x1424C8FB0 -> 0x140FA1810, XMConvertFloatToHalfStream).
        ApplyChargenMorphsInPlace(facebonesNif, facebonesShape, chargenTriPath, raceMorphTriPath, state)

        ' 2) Esqueletos de cara y de cuerpo. FMRS va a la capa MorphDeltaTransform (igual que el render en vivo); el bake lee
        ' GetGlobalTransform, que compone todas las capas. Al bodySkel se le aplica la MISMA pose que al faceSkel: ApplyBoneMorphPose solo
        ' escribe entradas cuya key existe en el diccionario destino, asi que en bodySkel esto fija el morph del hueso literal "Neck" (las
        ' entradas "skin_*" son no-op) — igual que el render.
        Dim faceSkel = LoadFaceSkeleton(state)
        Dim bodySkel = LoadBodySkeleton(state)
        ' pre-S7 paso 12c (unidad 4 de F1-5; re\paso12c\re_paso12c.md): la escena del modelo A es la de una referencia del CK. Su Load3D
        ' (CK 0x140D7BF50) sobrescribe el local de la raiz del 3D (el nodo raiz del archivo del esqueleto) con la posicion de la referencia
        ' (CK 0x140D7C7BC..7DE: 0, referencia nueva), la rotacion de sus angulos (CK 0x140D7C7E9..85A -> CK 0x140D7FB40 -> CK 0x14248EF30: la
        ' identidad exacta con angulos 0) y |GetScale| (CK 0x140D7C864..877; GetScale CK 0x140D72380 = 1,0 x la altura del NPC CK 0x140A9A2A0, la
        ' ley de ActorHeightLaw.Factor): RaizDelActor por PonerLaRaizDelActorEnEscena y la altura en la capa Morph de la raiz (ActorHeightLaw.Pose),
        ' como la vista (NpcMorphPoseResolver.BuildMergedNpcPose), junto con la pose FMRS.
        For Each sk In {faceSkel, bodySkel}
            If sk Is Nothing OrElse Not sk.HasSkeleton Then Continue For
            sk.PonerLaRaizDelActorEnEscena()
            sk.ApplyBoneMorphPose(PoseMath.MergePoses(ActorHeightLaw.Pose(state.EscalaDelActor, sk.NombreDeLaRaiz), state.FmrsPose))
        Next

        ' 3) pre-S7 paso 12e: los huesos de cloth de la escena del modelo A (re\paso12d\cloth\re_cloth_modelo_a.md, re\paso12e\cloth\re_cloth_12e.md).
        ' AttachHead CK 0x140EDA450 instancia la tela del pelo (CK 0x140EDA5E2 -> CK 0x1420E8DA0 -> CK 0x1420E39C0 -> CK 0x1420E9790 -> CK
        ' 0x1420E9EA0) ANTES de colgar el nodo de cara de la raiz del 3D (CK 0x140EDA692): la escena que ve es el esqueleto de CARA solo, y los
        ' nodos que crea son los que despues encuentra el GET por nombre del bake (CK 0x142B7E540, vt[0x180] CK 0x142B7E686). Una sola tela por
        ' NPC (BakeState.TelaDelModeloA); se crea en el esqueleto de cara de cada forma (un SkeletonInstance nuevo por forma).
        Dim noDefinidos As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
        Dim escenaNoDefinida As String = Nothing
        If faceSkel IsNot Nothing AndAlso faceSkel.HasSkeleton Then CrearLaTelaEnLaEscena(faceSkel, state.TelaDelModeloA, noDefinidos, escenaNoDefinida)

        ' ⛔ EL BAKE NO LLEVA FÍSICA. `GetGlobalTransform` compone también la capa `PhysicsDeltaTransform`, así que un esqueleto que ya
        ' hubiera simulado en el previewer metería el último frame de tela en un bake que TIENE que ser determinista y byte-idéntico (regla
        ' RENDER == BAKE: el render puede tener física, el bake no puede depender del reloj). Si algún día el bake DEBE llevar física, es una
        ' decisión del usuario, no un efecto colateral de haber dejado la capa puesta.
        faceSkel?.ResetPhysics()
        bodySkel?.ResetPhysics()
        Return New ModeloDeOrigen With {.FaceSkel = faceSkel, .BodySkel = bodySkel, .NodosNoDefinidos = noDefinidos, .EscenaNoDefinida = escenaNoDefinida}
    End Function

    ''' <summary>pre-S7 paso 12e: the hair of the scene of model A - the first head part of type 3 of the bake's list, in its order (AttachHead
    ''' CK <c>0x140EDA450</c> walks the head part list of CK <c>0x140A988E0</c>, CK <c>0x140EDA549</c>, and takes the ones of type 3,
    ''' <c>[hp+0x94] == 3</c> CK <c>0x140EDA5A0</c>; type 3 is a unique type of that list, CK <c>0x1409B5250</c>, so the list has at most one:
    ''' re_cloth_12e.md §1). The raw type of the record, not the effective type of the app's sub-parts. Nothing = no hair.</summary>
    Public Function PeloDelModeloA(cadenaDeHeadParts As IEnumerable(Of HeadPartResolver.HdptChainEntry)) As Canon.IHdpt
        If cadenaDeHeadParts Is Nothing Then Return Nothing
        For Each e In cadenaDeHeadParts
            If e?.Hdpt IsNot Nothing AndAlso e.Hdpt.TipoDeParte() = 3 Then Return e.Hdpt
        Next
        Return Nothing
    End Function

    ''' <summary>The <see cref="ConjuntoDeTela"/> of <paramref name="sk"/> for the hclClothData <paramref name="nombreDeLaTela"/> with its USED
    ''' transforms; Nothing when the hkaSkeleton has no bones, parents or referencePose for all of them.</summary>
    Private Function ConjuntoDe(nombreDeLaTela As String, sk As Havok.Canon.Objects.HkObj_HkaSkeleton, usados As HashSet(Of Integer)) As ConjuntoDeTela
        If sk Is Nothing OrElse sk.Bones Is Nothing OrElse sk.ParentIndices Is Nothing OrElse sk.ReferencePose Is Nothing Then Return Nothing
        Dim n = sk.Bones.Count
        If sk.ParentIndices.Count < n OrElse sk.ReferencePose.Count < n Then Return Nothing
        Return New ConjuntoDeTela With {
            .NombreDeLaTela = nombreDeLaTela,
            .Nombres = sk.Bones.Select(Function(b) b?.Name).ToArray(),
            .Padres = sk.ParentIndices.Take(n).ToArray(),
            .Referencia = sk.ReferencePose.Take(n).ToList(),
            .Usados = Enumerable.Range(0, n).Select(Function(i) usados.Contains(i)).ToArray()
        }
    End Function

    ''' <summary>Reads the cloth of <paramref name="pelo"/> as the CK loads it in the face node of model A (re_cloth_12e.md §2): the NIF is
    ''' <c>MODL</c> without its last 4 characters + <c>"_faceBones.nif"</c> (InitItem of the HDPT CK <c>0x1409B4F7D..FAF</c> -&gt; CK <c>0x140A94420</c>;
    ''' loaded by CK <c>0x140ED8EEF</c>), else the <c>MODL</c> (CK <c>0x140ED901D..76</c>); the hair's 3D is a clone of the FIRST direct child of
    ''' the root of the BSTriShape family (CK <c>0x140ECB51A..595</c>, CK <c>0x140ECABD0</c>), to which CK <c>0x140ED914E..91A1</c> adds the root's
    ''' extra data «CED»; CK <c>0x1420E8E09</c> takes the FIRST «CED» of the clone's list (CK <c>0x142497600</c> -&gt; CK <c>0x142495BD0</c>: every
    ''' BSClothExtraData is named «CED» in memory, CK <c>0x1420E3550</c> / <c>0x1420E360C</c>). Nothing = the CK creates no cloth.</summary>
    Private Function LeerTelaDelModeloA(pelo As Canon.IHdpt) As TelaDelModeloA
        If pelo Is Nothing OrElse String.IsNullOrEmpty(pelo.ModelFileName) Then Return Nothing     ' CK 0x140ED8F34..5E: no MODL, no 3D
        Dim edid = If(pelo.EditorID, "")
        Dim clave = MeshPathHelpers.NormalizeMeshKey(pelo.ModelFileName)
        Dim bytes As Byte() = Nothing
        If clave.Length >= 4 Then bytes = MeshPathHelpers.TryLoadMeshBytes(String.Concat(clave.AsSpan(0, clave.Length - 4), "_facebones.nif"))
        If bytes Is Nothing Then bytes = MeshPathHelpers.TryLoadMeshBytes(clave)
        If bytes Is Nothing Then Return Nothing
        Dim nif As New Nifcontent_Class_Manolo()
        Try
            nif.Load_Manolo(bytes)
        Catch ex As Exception
            Dim m = ex.Message
            Logger.LogLazy(Function() $"[FACEGEN-CK] hair '{edid}': its NIF did not load ({m}) - no cloth in the scene of model A")
            Return Nothing
        End Try
        Dim raiz = TryCast(nif.GetRootNode(), NiNode)
        If raiz Is Nothing OrElse raiz.Children Is Nothing Then Return Nothing
        Dim forma As BSTriShape = Nothing
        ' pre-S7 paso 15 ([ln-owner], rv-78; decision del usuario del 17-dic): the root's children array the CK walks is the one its NiStream
        ' link leaves - the CK links like the game (re\paso15\re_paso15.md §1: NiNode::LinkObject CK 0x142498760 = Fallout4.exe 0x1416BE1A0
        ' instruction for instruction, SetAt CK vt+0x218 / 0x142499590, SetParent CK 0x1424BE710, DetachChild CK 0x1424990C0, RemoveAt CK
        ' 0x14249B9B0: a child a later node lists is a null slot here), so the children of the engine's link (NifLinkLaw), in slot order
        For Each c In NifLinkLaw.EngineChildren(nif, NifLinkLaw.Link(nif), raiz)
            forma = TryCast(c, BSTriShape)
            If forma IsNot Nothing Then Exit For
        Next
        If forma Is Nothing Then Return Nothing
        Dim ced = If(PrimeraTela(nif, forma), PrimeraTela(nif, raiz))
        If ced Is Nothing Then Return Nothing

        Dim graph As HkxObjectGraph_Class
        Try
            graph = HkxObjectGraphParser_Class.BuildGraph(HkxPackfileParser_Class.Parse(ced))
        Catch ex As Exception
            Dim m = ex.Message
            Logger.LogLazy(Function() $"[FACEGEN-CK] hair '{edid}': its BSClothExtraData did not parse ({m}) - no cloth in the scene of model A")
            Return Nothing
        End Try
        ' The load of the CED (CK 0x1420E2DE0) reads the FIRST LEVEL variants of the packfile's hkRootLevelContainer by exact class name, in
        ' their order (hkRootLevelContainer::findObjectByType CK 0x141CD9BB0): the «hclClothData» ones to the array [ced+0x18] in order (CK
        ' 0x1420E2E70..F3D) and the «hkaSkeleton» ones to the scatter table of [ced+0x38] keyed by the object's address (CK 0x1420E2F43..3019
        ' -> CK 0x1420E6400; re_cloth_12e.md §4).
        Dim contenedor = Havok.Canon.Objects.HkObj_HkRootLevelContainer.Read(graph, graph.GetRootObject())
        If contenedor?.NamedVariants Is Nothing Then Return Nothing
        Dim variantes = contenedor.NamedVariants.Where(Function(v) v?.Variant IsNot Nothing).ToList()
        Dim datosDeTela = variantes.Where(Function(v) String.Equals(v.ClassName, Havok.Canon.Objects.HkObj_HclClothData.NombreDeClase, StringComparison.Ordinal)).
                                    Select(Function(v) Havok.Canon.Objects.HkObj_HclClothData.Read(graph, v.Variant)).ToList()
        ' pre-S7 paso 12i (rev12-13): the table keyed by the OBJECT each variant points to (its place in the packfile's data, which the load turns
        ' into the pointer the CK hashes), two variants to the same object = one entry, the first (CkTelaDelModeloA.TablaDeEsqueletos)
        Dim esqueletos = CkTelaDelModeloA.TablaDeEsqueletos(
            variantes.Where(Function(v) String.Equals(v.ClassName, Havok.Canon.Objects.HkObj_HkaSkeleton.NombreDeClase, StringComparison.Ordinal)).
                      Select(Function(v) (Objeto:=v.Variant.RelativeOffset, Esqueleto:=Havok.Canon.Objects.HkObj_HkaSkeleton.Read(graph, v.Variant)))).
            Where(Function(e) e.Esqueleto IsNot Nothing).ToList()
        Dim tela As New TelaDelModeloA()
        For Each cd In datosDeTela
            If cd Is Nothing Then Continue For
            ' The USED transforms: every hclSimpleMeshBoneDeformOperator of the hclClothData, whatever transform set it writes (CK
            ' 0x1420E9928..9B0: the operators [cd+0x48] / [cd+0x50] of type [op+0x18] = 0x11, which the constructor of that class writes, CK
            ' 0x14214D977; its array [op+0x28], 4 bytes per entry, index = the u16 boneOffset >> 6, CK 0x1420E9961..994).
            Dim usados As New HashSet(Of Integer)
            For Each op In If(cd.Operators, New List(Of Havok.Canon.Objects.HkObj_HclOperator)())
                If op?.Source Is Nothing OrElse Not String.Equals(op.Source.ClassName, Havok.Canon.Objects.HkObj_HclSimpleMeshBoneDeformOperator.NombreDeClase, StringComparison.Ordinal) Then Continue For
                Dim smb = Havok.Canon.Objects.HkObj_HclSimpleMeshBoneDeformOperator.Read(graph, op.Source)
                If smb?.TriangleBonePairs Is Nothing Then Continue For
                For Each par In smb.TriangleBonePairs
                    If par IsNot Nothing Then usados.Add((par.BoneOffset And &HFFFF) >> 6)
                Next
            Next
            For Each def In If(cd.TransformSetDefinitions, New List(Of Havok.Canon.Objects.HkObj_HclTransformSetDefinition)())
                ' The hkaSkeleton of the definition over the table (CkTelaDelModeloA.ConjuntoDeLaDefinicion: the prefix rule, CK
                ' 0x1420E9806..8C4). The table's order is the CRC-32 of each skeleton object's ADDRESS (CK 0x142003570, re_cloth_12e.md §4),
                ' which the file does not define: with one candidate it is that one; with two or more the set keeps every candidate with the
                ' identity of its object and InstanciarLaTela runs every order of the table (rev12-09 / rev12-12; 0 cases: every CED of the
                ' corpus brings one hkaSkeleton).
                Dim nombreDeLaTela = If(cd.Name, "")
                Dim cj = CkTelaDelModeloA.ConjuntoDeLaDefinicion(nombreDeLaTela, def?.Name, esqueletos, Function(sk) sk.Name,
                                                                 Function(sk) ConjuntoDe(nombreDeLaTela, sk, usados))
                If cj Is Nothing Then Continue For
                If cj.Candidatos IsNot Nothing Then
                    Dim dn = def.Name, nc = cj.Candidatos.Count
                    Logger.LogLazy(Function() $"[FACEGEN-CK] hair '{edid}': {nc} hkaSkeletons match the transform set '{dn}' - the CK picks by memory address; the nodes that differ between its choices are undefined")
                End If
                tela.Conjuntos.Add(cj)
            Next
        Next
        Return If(tela.Conjuntos.Count = 0, Nothing, tela)
    End Function

    ''' <summary>The first BSClothExtraData of the extra data list of <paramref name="objeto"/> (the GET by the name «CED», CK
    ''' <c>0x142495BD0</c>: linear, the first one), as the bytes of its packfile; Nothing if it has none.</summary>
    Private Function PrimeraTela(nif As Nifcontent_Class_Manolo, objeto As NiAVObject) As BSClothExtraData
        If objeto?.ExtraDataList Is Nothing Then Return Nothing
        For Each ref As NiRef In objeto.ExtraDataList.References
            If ref Is Nothing OrElse ref.Index < 0 OrElse ref.Index >= nif.Blocks.Count Then Continue For
            Dim ced = TryCast(nif.Blocks(ref.Index), BSClothExtraData)
            If ced IsNot Nothing Then Return ced
        Next
        Return Nothing
    End Function

    ''' <summary>The instancing of the cloth of model A on the face skeleton (CK <c>0x1420E9EA0</c> for every transform set,
    ''' re_cloth_modelo_a.md §1, re_cloth_12e.md §3): the ONE law is <see cref="CkTelaDelModeloA.InstanciarLaTela"/> (pre-S7 paso 12g, rev12-09),
    ''' which gives the operations of the scene and what the CK does not define, computed from the file; this executes them on
    ''' <paramref name="skel"/>: a created node (CK <c>0x142498B30</c>, <see cref="NodoNuevoDeLaTela"/>), AttachChild (<see cref="Colgar"/>) and
    ''' the R and T the CK writes (the scale is not written: the node's stays). A created node that does not end up hanging from the root of the 3D
    ''' is not found by the CK's lookup (CK <c>0x1425CDD70</c> walks from the root), so it leaves the skeleton's dictionary. The undefined names go
    ''' to <paramref name="noDefinidos"/>; a parent index outside [-1, n) leaves the whole scene undefined (<paramref name="escenaNoDefinida"/>):
    ''' the user's decision of 15-dec, the rule of rev12-04, no shape that reads them is baked.</summary>
    Private Sub CrearLaTelaEnLaEscena(skel As SkeletonInstance, tela As TelaDelModeloA, noDefinidos As Dictionary(Of String, String), ByRef escenaNoDefinida As String)
        If tela Is Nothing OrElse skel Is Nothing OrElse String.IsNullOrEmpty(skel.NombreDeLaRaiz) Then Return
        Dim raiz As HierarchiBone_class = Nothing
        If Not skel.SkeletonDictionary.TryGetValue(skel.NombreDeLaRaiz, raiz) OrElse raiz Is Nothing Then Return
        Dim padreDe As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
        For Each kv In skel.SkeletonDictionary
            If kv.Value IsNot Nothing AndAlso Not padreDe.ContainsKey(kv.Key) Then padreDe(kv.Key) = kv.Value.Parent?.BoneName
        Next
        Dim inst = CkTelaDelModeloA.InstanciarLaTela(tela, padreDe, skel.NombreDeLaRaiz)
        For Each kv In inst.NombresNoDefinidos
            noDefinidos(kv.Key) = kv.Value
        Next
        escenaNoDefinida = inst.EscenaNoDefinida
        Dim nodos As New Dictionary(Of String, HierarchiBone_class)(StringComparer.Ordinal)
        Dim nodo = Function(clave As String) As HierarchiBone_class
                       Dim hb As HierarchiBone_class = Nothing
                       If clave Is Nothing Then Return Nothing
                       If nodos.TryGetValue(clave, hb) Then Return hb
                       If clave.StartsWith("s:", StringComparison.Ordinal) Then skel.SkeletonDictionary.TryGetValue(clave.Substring(2), hb)
                       Return hb
                   End Function
        Dim creados As New List(Of HierarchiBone_class)
        For Each op In inst.Operaciones
            Select Case op.Tipo
                Case TipoDeOperacionDeTela.Crear
                    Dim nuevo = NodoNuevoDeLaTela(op.Nombre)
                    nodos(op.Clave) = nuevo
                    creados.Add(nuevo)
                Case TipoDeOperacionDeTela.Colgar
                    Dim h = nodo(op.Clave), p = nodo(op.ClavePadre)
                    If h IsNot Nothing AndAlso p IsNot Nothing Then Colgar(h, p, skel)
                Case TipoDeOperacionDeTela.Local
                    Dim h = nodo(op.Clave)
                    If h Is Nothing Then Continue For
                    Dim f = op.Filas
                    h.OriginalLocaLTransform = New Transform_Class With {
                        .Rotation = New Structs.Matrix33 With {.M11 = f(0), .M12 = f(1), .M13 = f(2), .M21 = f(3), .M22 = f(4), .M23 = f(5), .M31 = f(6), .M32 = f(7), .M33 = f(8)},
                        .Translation = op.T,
                        .Scale = If(h.OriginalLocaLTransform Is Nothing, 1.0F, h.OriginalLocaLTransform.Scale)}
                    If creados.Contains(h) Then h.LocalDelNif = h.OriginalLocaLTransform
            End Select
        Next
        ' what the CK's lookup does not find: a created node that does not hang from the root
        For Each c In creados
            Dim a = c, alcanzable = False
            Dim vistos As New HashSet(Of HierarchiBone_class)
            While a IsNot Nothing AndAlso vistos.Add(a)
                If a Is raiz Then alcanzable = True : Exit While
                a = a.Parent
            End While
            Dim hb As HierarchiBone_class = Nothing
            If Not alcanzable AndAlso Not String.IsNullOrEmpty(c.BoneName) AndAlso skel.SkeletonDictionary.TryGetValue(c.BoneName, hb) AndAlso hb Is c Then
                skel.SkeletonDictionary.Remove(c.BoneName)
                skel.InjectedBones.Remove(c.BoneName)
            End If
        Next
        If escenaNoDefinida IsNot Nothing Then
            Dim m = escenaNoDefinida
            Logger.LogLazy(Function() $"[FACEGEN-CK] {m} - no shape of this NPC is baked")
        ElseIf inst.NombresNoDefinidos.Count > 0 Then
            Dim nn = inst.NombresNoDefinidos.Count, m = inst.NombresNoDefinidos.First().Value
            Logger.LogLazy(Function() $"[FACEGEN-CK] {nn} node(s) of the scene of model A the CK does not define (e.g. {m}) - the shapes that read them are not baked")
        End If
    End Sub

    ''' <summary>pre-S7 paso 12f / 12g: why the node <paramref name="nombre"/> of the scene of model A is not defined by the CK (a name
    ''' <see cref="CkTelaDelModeloA.InstanciarLaTela"/> leaves undefined: its node, or its chain of locals to the root, is not the same in every
    ''' choice of the CK, or passes through a local the CK does not write); Nothing when it is defined.</summary>
    Private Function TelaNoDefinida(nombre As String, modelo As ModeloDeOrigen) As String
        If modelo?.NodosNoDefinidos Is Nothing OrElse String.IsNullOrEmpty(nombre) Then Return Nothing
        Dim m As String = Nothing
        Return If(modelo.NodosNoDefinidos.TryGetValue(nombre, m), m, Nothing)
    End Function

    ''' <summary>A NiNode the cloth creates (CK <c>0x141FFC090</c> + CK <c>0x142498B30</c>: local the identity, R of CK <c>.rdata 0x142FC3020</c> /
    ''' <c>0x142FC3040</c> / <c>0x142FAAA50</c>, T 0, S 1,0, CK <c>0x1424BE880</c> -&gt; CK <c>0x142490920</c>), detached until <see cref="Colgar"/>.</summary>
    Private Function NodoNuevoDeLaTela(nombre As String) As HierarchiBone_class
        Dim identidad As New Transform_Class With {
            .Rotation = New Structs.Matrix33 With {.M11 = 1.0F, .M22 = 1.0F, .M33 = 1.0F},
            .Translation = System.Numerics.Vector3.Zero,
            .Scale = 1.0F}
        ' JuegoDelMotor is not set: it is read only on a chain's root (HierarchiBone_class.JuegoDelMotor), and every node the cloth creates
        ' hangs from the scene (Colgar: from its parent, the node of bone 0 or the root of the 3D).
        Return New HierarchiBone_class With {.BoneName = nombre, .OriginalLocaLTransform = identidad, .LocalDelNif = identidad}
    End Function

    ''' <summary>AttachChild (CK <c>vt[0x1E0]</c>): <paramref name="hijo"/> leaves its parent and hangs from <paramref name="padre"/>; a new node
    ''' enters the scene, so the bake's GET by name finds it (the first of that name stays: the CK's lookup walks the scene in child order and
    ''' the created nodes come after the skeleton's).</summary>
    Private Sub Colgar(hijo As HierarchiBone_class, padre As HierarchiBone_class, skel As SkeletonInstance)
        If hijo.Parent IsNot Nothing Then
            hijo.Parent.Childrens.Remove(hijo)
        Else
            skel.SkeletonStructure.Remove(hijo)
        End If
        hijo.Parent = padre
        padre.Childrens.Add(hijo)
        If Not String.IsNullOrEmpty(hijo.BoneName) AndAlso Not skel.SkeletonDictionary.ContainsKey(hijo.BoneName) Then
            skel.SkeletonDictionary.Add(hijo.BoneName, hijo)
            skel.InjectedBones.Add(hijo.BoneName)
        End If
    End Sub

    ''' <summary>Los bytes del <c>NiBinaryExtraData</c> de nombre <paramref name="nombre"/> de la forma (el GET por nombre del CK,
    ''' <c>0x142497600</c>), o Nothing si la forma no lo trae. Los dos del bake viven en la forma del <c>_faceBones</c>:
    ''' <c>CustomizationRemapData</c> (<c>0x142B7E460</c>) y <c>CustomizationRemapNewBonesData</c> (<c>0x142B7E540</c>).</summary>
    Private Function ExtraDataBinario(nif As Nifcontent_Class_Manolo, shape As INiShape, nombre As String) As Byte()
        If nif Is Nothing OrElse shape Is Nothing Then Return Nothing
        Dim av = TryCast(shape, NiAVObject)
        If av Is Nothing OrElse av.ExtraDataList Is Nothing Then Return Nothing
        For Each ref As NiRef In av.ExtraDataList.References
            Dim ed = TryCast(nif.Blocks(ref.Index), NiBinaryExtraData)
            If ed Is Nothing Then Continue For
            If String.Equals(ed.Name?.String, nombre, StringComparison.OrdinalIgnoreCase) Then
                Return If(ed.BinaryData.Data Is Nothing, Array.Empty(Of Byte)(), ed.BinaryData.Data.ToArray())
            End If
        Next
        Return Nothing
    End Function

    ''' <summary>EL PESO QUE HORNEA el bake del CK: el mapa del pase de peso del bake (CK <c>0x140A91F80</c>, gemelo del pase del juego
    ''' FO4 <c>0x140651AC0</c>: <see cref="BoneScaleArray.MapaDePeso"/>, k CK <c>0x140A92042..0C2</c> y cada eje CK <c>0x140AAE5AD..6EA</c> con el mismo
    ''' orden de operaciones; el MRSV por el setter de la carga del CK <c>0x140A90F63..FA7</c> -&gt; CK <c>0x140A9C220</c>, gemelo de
    ''' FO4 <c>0x14065EC00</c>) con el MWGT CRUDO como lo carga el CK (<see cref="Canon.CanonInterpretacion.PesoQueLeeElCk"/>: el centinela
    ''' entra a la formula; sin MWGT, el 1/3 del constructor del CK). Va SIN filtrar: la compuerta 0,5 &lt; X es de la paleta
    ''' (<see cref="EngineCompositor.PaletteFo4"/>, CK <c>0x142B771EA..F1</c>). Con el centinela X sale NaN en toda fila <c>_skin</c> del corpus
    ''' y la paleta no aplica nada (ParityGate <c>bone-scale-array</c> [bsa-peso-ck], que corre el codigo del CK).
    ''' <list type="bullet">
    ''' <item>Sin ARMA sculpt ni NNAM: la regla por geometria del bake (CK <c>0x140AAFAB0</c>, gemela de FO4 <c>0x140665140</c>) solo da la NNAM y el
    ''' sculpt a las geometrias de la lista de armaduras o del declarante; una head part no es ARMA (re_paso12.md §2.1).</item>
    ''' </list>
    ''' Sede unica: el bake (<see cref="ComputeBakedVertices"/>) y la CLI (<c>--facegengate</c>, la columna del peso). Bone Data es exclusivo de
    ''' Fallout 4: sin raza de Fallout 4, Nothing.</summary>
    Friend Function MapaDePesoDelHorneado(npc As Canon.INpc, raza As Canon.IRace, esMujer As Boolean) As Dictionary(Of String, System.Numerics.Vector3)
        If npc Is Nothing Then Return Nothing
        Dim razaFo4 = TryCast(raza, Canon.RaceFO4)
        If razaFo4 Is Nothing Then Return Nothing
        Dim wt = npc.PesoQueLeeElCk(0)
        Dim wm = npc.PesoQueLeeElCk(1)
        Dim wf = npc.PesoQueLeeElCk(2)
        If Not wt.HasValue OrElse Not wm.HasValue OrElse Not wf.HasValue Then Return Nothing
        Return BoneScaleArray.MapaDePeso(razaFo4, esMujer, wt.Value, wm.Value, wf.Value, npc.ValoresDeRegionCorporal())
    End Function

    ''' <summary>Per-NPC bake context. Built once at the start of a BuildCharGen run and
    ''' reused for every shape in the HDPT chain.</summary>
    Public Class BakeState
        Public Property NpcFormID As UInteger
        Public Property RaceFormID As UInteger
        Public Property IsFemale As Boolean
        ''' <summary>NPC_Data with overlay applied (LooksMenu preset folded in).</summary>
        Public Property NpcData As NPC_Data
        Public Property Race As Canon.IRace
        Public Property RaceMorphValueDefs As IReadOnlyList(Of Canon.RaceFO4_MorphValues)
        Public Property RaceMorphPresetDefs As List(Of RACE_MorphPresetDef)
        Public Property FmrsPose As Poses_class
        Public Property PluginManager As PluginManager
        ''' <summary>Cached chargen TRI parses, keyed by normalized mesh path. The same .tri
        ''' is referenced by multiple HDPTs in some cases (rare for face).</summary>
        Public Property TriHeadCache As New Dictionary(Of String, TriHeadFile)(StringComparer.OrdinalIgnoreCase)
        ''' <summary>Bytes del esqueleto de CARA, resueltos una vez por NPC (ver <c>LoadFaceSkeleton</c>).</summary>
        Public Property FaceSkeletonBytes As Byte() = Nothing
        ''' <summary>Key normalizada del esqueleto de CUERPO, resuelta una vez por NPC (ver <c>LoadBodySkeleton</c>).
        ''' "" = todavía sin resolver; "-" = la raza no declara ninguno (negativo cacheado).</summary>
        Public Property BodySkeletonKey As String = ""
        ''' <summary>pre-S7 paso 12c: |GetScale| de la referencia del modelo A del bake del CK (CK 0x140D72380: la escala de la referencia, 100 x
        ''' 0,01 = 1,0, por la altura del NPC CK 0x140A9A2A0), que Load3D escribe en la escala de la raiz del 3D (CK 0x140D7C864..877).</summary>
        Public Property EscalaDelActor As Single = 1.0F
        ''' <summary>pre-S7 paso 12e: the hair whose cloth AttachHead (CK <c>0x140EDA450</c>) instances in the scene of model A: the first head
        ''' part of type 3 of the bake's list (<see cref="PeloDelModeloA"/>); Nothing = no hair.</summary>
        Public Property PeloDelModeloA As Canon.IHdpt
        Private ReadOnly _tela As Lazy(Of TelaDelModeloA)
        Public Sub New()
            _tela = New Lazy(Of TelaDelModeloA)(Function() LeerTelaDelModeloA(PeloDelModeloA), Threading.LazyThreadSafetyMode.ExecutionAndPublication)
        End Sub
        ''' <summary>The cloth of <see cref="PeloDelModeloA"/>, read once per NPC (<see cref="LeerTelaDelModeloA"/>); Nothing = no cloth.</summary>
        Public ReadOnly Property TelaDelModeloA As TelaDelModeloA
            Get
                Return _tela.Value
            End Get
        End Property
    End Class

    ''' <summary>Build a BakeState for one NPC. Loads NPC, applies LooksMenu overlay, parses
    ''' RACE, resolves face regions JSON, builds FMRS pose. Returns Nothing if NPC or RACE
    ''' resolution fails.</summary>
    ''' <param name="npcDataResuelto">⛔⛔ EL RECORD YA RESUELTO por el llamador. Los DOS llamadores
    ''' acaban de resolverlo con la MISMA ley --`ResolveOverlaidNpcData`, autoria sobre la base heredada--
    ''' y despues esta funcion lo volvia a caminar: tres caminatas por repintado y dos por horneado, de
    ''' las cuales el medidor de costo solo ve la primera. Cada caminata re-parsea el record, sondea la
    ''' cadena, arma la sombra del terminal y COPIA el record.
    ''' <para>Nothing = el llamador no lo tiene y esta funcion camina, como antes.</para></param>
    ''' <param name="cadenaDeHeadParts">pre-S7 paso 12e: the bake's head part list in its order, the SAME the caller bakes or draws
    ''' (<see cref="HeadPartResolver.BakeShapeChain"/>); the bake takes from it the hair of the scene of model A. OBLIGATORY on purpose, like
    ''' <paramref name="npcDataResuelto"/>: an optional one would let a caller forget it and bake without the cloth. Nothing only where there is
    ''' no Fallout 4 head (the Skyrim SE probe).</param>
    Public Function BuildBakeState(npcFormID As UInteger,
                                    pluginManager As PluginManager,
                                    appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset),
                                    facialBoneRegions As FacialBoneRegionsFile,
                                    resolveLvlnPick As Func(Of NPC_TemplateCategory, UInteger, UInteger),
                                    npcDataResuelto As NPC_Data,
                                    cadenaDeHeadParts As IEnumerable(Of HeadPartResolver.HdptChainEntry)) As BakeState
        ' ⛔⛔ ESTA es la caminata que alimenta el horneado de cabeza. El resolvedor de hoja se habia
        ' puesto en otra llamada de `MainForm` que solo aporta raza y genero, asi que el estado del bake
        ' seguia clavando la primera hoja: en un mismo repintado habia dos terminales distintos.
        ' ⛔⛔ NO CAMINA: el record llega resuelto. El parametro es OBLIGATORIO a proposito --
        ' mientras fue opcional, la rama que caminaba no la usaba ningun llamador de produccion: era un
        ' modo que existia "para no romper", y este arbol tiene la regla de que eso no va.
        Dim npcData = npcDataResuelto
        If npcData Is Nothing Then Return Nothing

        Dim raceRec = pluginManager.GetRecord(npcData.Record.Race)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return Nothing
        Dim race = Canon.CanonRecords.Race(raceRec, pluginManager)
        ' MorphValues/MorphPresets son exclusivos de Fallout 4 — Skyrim no los declara en RACE. Con
        ' otra raza la lista queda VACIA, no nula: el modelo anterior la declaraba ya construida, asi
        ' que un record sin esos subrecords daba una lista sin elementos.
        Dim raceFo4 = TryCast(race, Canon.RaceFO4)
        Dim valoresDeMorfo As IReadOnlyList(Of Canon.RaceFO4_MorphValues) =
            If(raceFo4 Is Nothing, New List(Of Canon.RaceFO4_MorphValues)(), raceFo4.MorphValues)

        Dim fmrsPose As Poses_class = Nothing
        If facialBoneRegions IsNot Nothing Then
            ' NNAM ("Neck Fat Adjustments Scale") is deliberately NOT included in the bake. It is a
            ' CK RUNTIME scale of the shared "Neck" bone (head+body) applied to the live skeleton —
            ' empirically validated 2026-06-17 that CK does NOT bake it into FaceGeom. The render
            ' path gives it to the skins that take it (scale array, pre-S7 paso 11); the bake stays NNAM-free.
            fmrsPose = FaceBonePoseBuilder.BuildFaceBoneTransforms(npcData, facialBoneRegions)
        End If

        ' pre-S7 paso 12c: la altura del NPC del CK (CK 0x140A9A2A0, gemela de FO4 0x14065A450): (Min [npc+0x304] + (Max [npc+0x308] - Min) x
        ' sorteo) x la de la raza por sexo [race+0x1C8 + sexo*4], 1,0 para el jugador ([npc+0x14] = 7); por la escala de la referencia nueva
        ' (u16 100 x 0,01 de CK .rdata 0x142FA7BF8 = 1,0; GetScale CK 0x140D72380). Es ActorHeightLaw.Factor. El sorteo (CK 0x1420084F0: la tabla
        ' de 512 por el FormID de la referencia) usa el FormID que el constructor de TESForm (CK 0x1408C1AC0..ADE) toma de un contador de la
        ' sesion del CK, que la imagen no define: la app toma el MEDIO del rango, como la vista (decision D1 del usuario, 3-dic; el bake hornea
        ' lo que la vista muestra, rv-82). Min / Max por la lectura del motor (ActorHeightLaw.AlturasDelNpc).
        Dim alturas = ActorHeightLaw.AlturasDelNpc(If(npcData.Record.TieneAltura(), npcData.Record.Altura(), CType(Nothing, Single?)),
                                                    If(npcData.Record.TieneAlturaMaxima(), npcData.Record.AlturaMaxima(), CType(Nothing, Single?)),
                                                    Config_App.Game_Enum.Fallout4)
        Dim escalaDelActor = ActorHeightLaw.Factor(race, npcData.Record.ConfigurationFlagsFemale, npcFormID = 7UI, alturas.Min, alturas.Max, 1.0F,
                                                   Config_App.Game_Enum.Fallout4)

        Return New BakeState With {
            .EscalaDelActor = escalaDelActor,
            .PeloDelModeloA = PeloDelModeloA(cadenaDeHeadParts),
            .NpcFormID = npcFormID,
            .RaceFormID = npcData.Record.Race,
            .IsFemale = npcData.Record.ConfigurationFlagsFemale,
            .NpcData = npcData,
            .Race = race,
            .RaceMorphValueDefs = valoresDeMorfo,
            .RaceMorphPresetDefs = raceFo4.ReadMorphPresetsFlat(npcData.Record.ConfigurationFlagsFemale),
            .FmrsPose = fmrsPose,
            .PluginManager = pluginManager
        }
    End Function

    ''' <summary>El bake de una forma: <see cref="ComputeBakedVertices"/> escrito en la forma plana clonada (el modelo B del CK, que el
    ''' exportador <c>0x140AA8B40</c> reescribe con la salida de <c>ApplyCustomizationRemap</c> <c>0x142B7E7F0</c>, <c>0x142B7E9D3..A69</c>).
    ''' Devuelve False si el CK no hornearia la forma (ver <see cref="ComputeBakedVertices"/>): la forma queda como esta, como la deja el CK
    ''' cuando su exportador salta el remap.
    '''
    ''' Precondiciones: la forma plana clonada vive en <paramref name="destNif"/>; el NIF <c>_faceBones</c> esta recien cargado (del llamador)
    ''' y su forma tiene la misma cantidad y orden de vertices que la plana (el apareo del exportador, <c>0x140AA8BAC..C04</c>).
    '''
    Public Function BakeShape(state As BakeState,
                               destNif As Nifcontent_Class_Manolo,
                               clonedOrigShape As INiShape,
                               facebonesNif As Nifcontent_Class_Manolo,
                               facebonesShape As INiShape,
                               chargenTriPath As String,
                               Optional raceMorphTriPath As String = Nothing,
                               Optional ByRef informe As InformeDelHorneado = Nothing) As Boolean
        Dim baked = ComputeBakedVertices(state, destNif, clonedOrigShape, facebonesNif, facebonesShape,
                                          chargenTriPath, raceMorphTriPath, informe)
        If baked Is Nothing Then Return False

        ' The CK writes the baked vertex as halves with its own conversion (CK 0x142B7EA33..69 -> CK 0x140FA1810; CK 0x1424C8FB0 -> the same
        ' converter): CkBakeVertex.HalfDelCk. NiflySharp stores a half-precision position as (Half) (round to nearest even on the whole value,
        ' BSTriShape.SetVertexPositions), which differs from the CK below 2^-14 (the CK truncates before rounding) and from 65504 to 65520
        ' (the CK gives the infinity). Where the two halves differ the coordinate goes in as the CK's half (exact, so (Half) keeps it); where
        ' they agree it goes in as computed (the stored half is the same and nothing else of the NIF changes).
        Dim geomOut = ShapeGeometryFactory.[For](clonedOrigShape, destNif)
        Dim tri = TryCast(clonedOrigShape, BSTriShape)
        If tri IsNot Nothing AndAlso Not tri.IsFullPrecision Then
            For i = 0 To baked.Count - 1
                Dim p = baked(i), antes = informe.CoordenadasConvertidasComoElCk
                Dim c As New System.Numerics.Vector3(CoordenadaComoElCk(p.X, informe), CoordenadaComoElCk(p.Y, informe), CoordenadaComoElCk(p.Z, informe))
                If informe.CoordenadasConvertidasComoElCk <> antes Then baked(i) = c
            Next
            If informe.CoordenadasConvertidasComoElCk > 0 Then
                Dim nConv = informe.CoordenadasConvertidasComoElCk, npcC = state.NpcFormID, shC = If(clonedOrigShape.Name?.String, "")
                Logger.LogLazy(Function() $"[FACEGEN-CK] npc=0x{npcC:X8} shape='{shC}': {nConv} coordinate(s) written with the CK's half conversion (0x140FA1810), different from round-to-nearest-even")
            End If
        End If
        geomOut.SetVertexPositions(baked)
        Try : geomOut.UpdateBounds() : Catch : End Try
        Return True
    End Function

    ''' <summary>One baked coordinate as the CK stores it: its half by <see cref="CkBakeVertex.HalfDelCk"/> when that differs, bit for bit, from
    ''' the (Half) NiflySharp would store (then the exact value of the CK's half, counted in <paramref name="informe"/>); else the coordinate
    ''' as computed.</summary>
    Private Function CoordenadaComoElCk(x As Single, ByRef informe As InformeDelHorneado) As Single
        Dim ck = CkBakeVertex.HalfDelCk(x)
        If BitConverter.HalfToUInt16Bits(ck) = BitConverter.HalfToUInt16Bits(CType(x, System.Half)) Then Return x
        informe.CoordenadasConvertidasComoElCk += 1
        Return CType(ck, Single)
    End Function

    ''' <summary>Why the bake does not bake a shape (pre-S7 paso 12, ronda 12, rev12-02 / rev12-04): the shape stays as the plain NIF, without
    ''' the chargen morph, as the CK leaves it when its exporter skips the remap. Every reason is logged (<c>[FACEGEN-CK]</c>, with the CK's
    ''' message where the CK has one) and counted in the batch summary by <c>FaceGenBuilder</c>.</summary>
    Public Enum MotivoSinHornear
        Ninguno = 0
        ''' <summary>The shapes do not pair (vertex count, a skin record that is not of four slots, no bones): the CK's exporter pairs a
        ''' geometry of model B with the one of model A by data and vertex count (CK 0x140AA8BAC..C04) and the remap reads four slots
        ''' (CK 0x142B822E0).</summary>
        SinAparear
        ''' <summary>A bone of <c>CustomizationRemapNewBonesData</c> is not in the scene of model A: CK 0x142B7E6F4..714, «Bone '%s' missing from
        ''' '%s' - baking aborted».</summary>
        HuesoNuevoFueraDeLaEscena
        ''' <summary><c>CreateCustomizationRemap</c> does not find a bone of the plain skin: CK 0x142B7F25F..27E, «Unable to find bone %s in
        ''' facebones nif. Chargen bake will fail».</summary>
        HuesoSinEncontrarEnFaceBones
        ''' <summary><c>CustomizationRemapData</c> shorter than 12 bytes per vertex: the CK only warns («Customization remap extra data size
        ''' mismatch», CK 0x142B7E486..4AB) and reads 12·i past the block (CK 0x142B7E9AA..B2). Memory the CK does not define: not baked (the
        ''' user's decision rev12-04, 14-dec).</summary>
        RemapMasCortoQueLosVertices
        ''' <summary><c>CreateCustomizationRemap</c>: a bone byte of the plain record past the plain skin's bones: the CK warns
        ''' («CreateCustomizationRemap : invalid index in destination buffer.», CK 0x142B7F2C9..2E1) and reads its index table past it
        ''' (CK 0x142B7F2E6). Memory the CK does not define: not baked (rev12-04).</summary>
        IndiceFueraDeLaSkinDelDestino
        ''' <summary>pre-S7 paso 12g (rev12-10): <c>CreateCustomizationRemap</c> counts the bones in a byte (CK 0x142B7ED6D..77, 0x142B7EDF2..FC,
        ''' 0x142B7F1C5..1D3): with 256 or more bones in a list and the name not before the counter wraps, the loop never leaves and the CK
        ''' never writes the bake.</summary>
        ElCkNoTermina
        ''' <summary>A record slot that weighs names a bone past the palette: SkinBlend does not bound the byte (CK 0x142B822E0) and reads
        ''' memory the bake did not define: not baked (rev12-04).</summary>
        IndiceFueraDeLaPaleta
        ''' <summary>The palette has more bones than the skin's scale array (the bones <c>CreateCustomizationRemap</c> appends, CK 0x142B864D0 -&gt;
        ''' CK 0x1424AD670, which grows the BoneData and not the array): UpdateBoneMatrices reads entry i without bound (CK 0x142B7719A..1AA),
        ''' memory the CK does not define: not baked (rev12-04).</summary>
        ArregloMasCortoQueLaPaleta
        ''' <summary>pre-S7 paso 12f / 12g: a shape whose palette reads a node of the scene of model A the cloth instancing (CK 0x1420E9EA0)
        ''' leaves in memory the CK does not define (CkTelaDelModeloA.InstanciarLaTela): a name whose node or chain of locals is not the same
        ''' with every hkaSkeleton the CK may pick by address (CK 0x1420E9806..8C4) or passes through a local whose model pose reads the
        ''' unwritten output of CK 0x141E70430; or ANY shape of the NPC when a parent index is outside [-1, n) (CK 0x1420EAA86..B46 reads the
        ''' node array past it, calls a virtual of it and attaches to it). Not baked (the user's decision of 15-dec, the rule of rev12-04).</summary>
        TelaConMemoriaNoDefinida
    End Enum

    ''' <summary>What the bake of one shape reports to its caller: the reason it was not baked (<see cref="MotivoSinHornear"/>, with the bone
    ''' or the record), the warning of a <c>CustomizationRemapData</c> of length other than 12·n that is baked anyway (longer: the CK reads
    ''' the first 12·n bytes, CK 0x142B7E486..4AB only warns), and the coordinates written with the CK's half conversion.</summary>
    Public Structure InformeDelHorneado
        Public Motivo As MotivoSinHornear
        Public Detalle As String
        Public RemapDeLargoDistinto As Boolean
        Public CoordenadasConvertidasComoElCk As Integer
    End Structure

    ''' <summary>The log line of a shape that is not baked (English, with the CK's message where the CK has one).</summary>
    Private Sub RegistrarSinHornear(state As BakeState, forma As INiShape, ByRef informe As InformeDelHorneado, motivo As MotivoSinHornear, detalle As String)
        informe.Motivo = motivo
        informe.Detalle = detalle
        Dim npc = If(state Is Nothing, 0UI, state.NpcFormID), sh = If(forma?.Name?.String, ""), d = detalle
        Logger.LogLazy(Function() $"[FACEGEN-CK] npc=0x{npc:X8} shape='{sh}' NOT BAKED ({motivo}): {d} — written without the chargen morph")
    End Sub

    ''' <summary>Devuelve las posiciones horneadas SIN escribirlas en ninguna forma. Es el cuerpo real del bake; <see cref="BakeShape"/> es esto
    ''' + <c>SetVertexPositions</c>.
    ''' <para>Existe separado porque el PREVIEW también las necesita: <see cref="HeadBakeService"/> las entrega como geometría base de la forma
    ''' plana (<c>IBaseGeometryProvider</c>) en vez de escribirlas al NIF. <b>UNA sola implementación</b> para bake y render.</para>
    ''' <para>Devuelve <c>Nothing</c> si falta un insumo, si las formas no aparean (cantidad de vertices, registro de skin de 4 ranuras) o si el
    ''' CK no hornearia la forma: un hueso de <c>CustomizationRemapNewBonesData</c> que no esta en la escena del modelo A (CK
    ''' <c>0x142B7E6F4..714</c>, «Bone '%s' missing from '%s' - baking aborted»), un hueso del plano que <c>CreateCustomizationRemap</c> no
    ''' encuentra (<c>0x142B7F25F..27E</c>, «Unable to find bone %s in facebones nif»), o un registro que nombra un hueso fuera de la paleta
    ''' (el CK leeria fuera de ella).</para></summary>
    Public Function ComputeBakedVertices(state As BakeState,                                           destNif As Nifcontent_Class_Manolo,                                           clonedOrigShape As INiShape,                                           facebonesNif As Nifcontent_Class_Manolo,                                           facebonesShape As INiShape,                                           chargenTriPath As String,                                           Optional raceMorphTriPath As String = Nothing,                                           Optional ByRef informe As InformeDelHorneado = Nothing) As List(Of System.Numerics.Vector3)
        ' pre-S7 paso 9, rev9-01: one Link of each NIF for every world of the bake; paso 12: the `_faceBones`' too (the geometry's world
        ' translation, the fallback of its bones)
        Using ambitoPlano = NifStaticState.Ambito(destNif), ambitoOrigen = NifStaticState.Ambito(facebonesNif)
            Return ComputeBakedVerticesEnElAmbito(state, destNif, clonedOrigShape, facebonesNif, facebonesShape, chargenTriPath, raceMorphTriPath, informe)
        End Using
    End Function

    ''' <summary>The vertices of a shape of a worn garment whose ARMA has «Has FaceBones Model» (MO2F / MO3F bit 0), as the game computes them
    ''' when it attaches it (<c>AttachSkinnedObject</c>, FO4 <c>0x14035EA7F..B02</c>): the <c>_faceBones</c> is a model of its own; the visitor
    ''' <c>0x140663E50</c> composes the FMRS on the local of each of ITS nodes whose name starts with «skin_bone» (<c>0x140665E30</c>,
    ''' <c>0x140665F4D</c>; <c>0x14065F600</c>), and the transfer to the plain shape (<c>0x14065F340</c> -&gt; <c>0x140661870</c> -&gt;
    ''' <c>0x141835390</c> / <c>0x141835730</c>) reads the worlds of that tree. Its skins carry no weight scale array: of the three callers of
    ''' <c>0x140652550</c>, the one of the transfer (<c>0x140661982</c>, only for a shape with new bones) passes a null map (<c>0x14035EAAA</c>) and
    ''' the other two (<c>0x140360687</c>, <c>0x1406652F0</c>) never get this model; the weight goes to the drawn clone, the view's palette. The
    ''' palette and the blend are the CK's (FO4 <c>0x141837500</c> = CK <c>0x142B81F90</c>, FO4 <c>0x141837850</c> = CK <c>0x142B822E0</c>), so the rest is
    ''' <see cref="FormaDelCk"/> and <see cref="VerticesDelHorneado"/>. The game stores each coordinate as a half (FO4 <c>0x141835390</c> -&gt;
    ''' FO4 <c>0x1416E5AD0</c>, directly or through FO4 <c>0x1416E4F60</c>), and what comes after (the body morphs, the palette) reads that half: the
    ''' conversion FO4 <c>0x1416E5B21..BBD</c> is the CK's <c>0x140FA1810</c> instruction by instruction, <see cref="CkBakeVertex.HalfDelCk"/>.
    ''' Nothing: the game leaves the plain shape.</summary>
    ''' <param name="arbol">The garment NIF's own tree (<see cref="SkeletonInstance.LoadFromNif"/>), read once per NIF by the caller.</param>
    Public Function VerticesDeLaPrenda(state As BakeState, destNif As Nifcontent_Class_Manolo, destShape As INiShape,
                                       facebonesNif As Nifcontent_Class_Manolo, facebonesShape As INiShape, arbol As SkeletonInstance) As List(Of System.Numerics.Vector3)
        arbol.ApplyBoneMorphPose(PoseDeLaPrenda(state.FmrsPose))
        Dim modelo As New ModeloDeOrigen With {.FaceSkel = arbol, .SinArregloDePeso = True}
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode facebones [garment-source] directed mutants, one per law: the NPC's face skeleton in place of the garment's
        ' own tree; the weight's scale array back in the transfer (both, the law of a head part, were the code of before 23-dec-2026)
        If NpcGateMutant.Activo("fb-garment-face-skeleton") Then
            modelo.FaceSkel = LoadFaceSkeleton(state)
            modelo.FaceSkel.ApplyBoneMorphPose(PoseDeLaPrenda(state.FmrsPose))
        End If
        If NpcGateMutant.Activo("fb-garment-weight-array") Then modelo.SinArregloDePeso = False
#End If
        Dim informe As New InformeDelHorneado
        Using ambitoPlano = NifStaticState.Ambito(destNif), ambitoOrigen = NifStaticState.Ambito(facebonesNif)
            Dim forma = FormaDelCk(state, modelo, destNif, destShape, facebonesNif, facebonesShape, informe)
            If forma Is Nothing Then Return Nothing
            Return VerticesDelHorneado(state, destShape, forma, informe)?.ConvertAll(
                Function(v) New System.Numerics.Vector3(CSng(CkBakeVertex.HalfDelCk(v.X)), CSng(CkBakeVertex.HalfDelCk(v.Y)), CSng(CkBakeVertex.HalfDelCk(v.Z))))
        End Using
    End Function

    ''' <summary>The shape of a garment's <c>_faceBones</c> that feeds <paramref name="destShape"/>, or Nothing: the game leaves that shape plain and
    ''' goes on with the next (FO4 <c>0x140661870</c>). It walks the direct children of the plain model's root (<c>0x140661890..8AC</c>), takes the
    ''' geometries with a skin (<c>0x1406618B8..CF</c>), and pairs each with the FIRST direct child of the other root with the same name
    ''' (<c>0x140661902</c>: a BSFixedString, without case) and the same vertex count (<c>0x140661916..924</c>). The names of the
    ''' <c>_faceBones</c> lose their «_faceBones» before that, in its geometries with a skin and only there (<c>0x140360450</c> -&gt;
    ''' <c>0x1403617D0</c>, called at <c>0x14035EA97</c>: the first occurrence, without case, <see cref="NameUtils.StripFaceBonesSuffix"/>).</summary>
    Public Function ParejaDeLaPrenda(destNif As Nifcontent_Class_Manolo, destShape As INiShape, facebonesNif As Nifcontent_Class_Manolo) As INiShape
        If Not EngineSkinLaw.HasSkin(destNif, destShape) Then Return Nothing
        Using ambitoPlano = NifStaticState.Ambito(destNif), ambitoOrigen = NifStaticState.Ambito(facebonesNif)
            Dim hijas = Function(nif As Nifcontent_Class_Manolo) NifLinkLaw.EngineChildren(nif, NifLinkLaw.Arbol(nif), nif.GetRootNode()).OfType(Of INiShape)()
            If Not hijas(destNif).Contains(destShape) Then Return Nothing
            Dim nombre = If(destShape.Name?.String, ""), n = ShapeGeometryFactory.[For](destShape, destNif).VertexCount
            Dim nombreDelOrigen = Function(s As INiShape) If(EngineSkinLaw.HasSkin(facebonesNif, s), NameUtils.StripFaceBonesSuffix(If(s.Name?.String, "")), If(s.Name?.String, ""))
            Return hijas(facebonesNif).FirstOrDefault(Function(s) String.Equals(nombreDelOrigen(s), nombre, StringComparison.OrdinalIgnoreCase) AndAlso
                                                                  ShapeGeometryFactory.[For](s, facebonesNif).VertexCount = n)
        End Using
    End Function

    ''' <summary>The entries of the FMRS pose the garment's visitor applies: the nodes whose name starts with «skin_bone», without case
    ''' (FO4 <c>0x140665E30</c>: the match has to be at the name's first character, <c>0x140665F4D</c>).</summary>
    Private Function PoseDeLaPrenda(fmrs As Poses_class) As Poses_class
        If fmrs Is Nothing Then Return Nothing
        Return New Poses_class With {
            .Name = fmrs.Name, .Source = fmrs.Source,
            .Transforms = fmrs.Transforms.Where(Function(kv) kv.Key.StartsWith("skin_bone", StringComparison.OrdinalIgnoreCase)).
                                          ToDictionary(Function(kv) kv.Key, Function(kv) kv.Value, StringComparer.OrdinalIgnoreCase)}
    End Function

    ''' <summary><see cref="ComputeBakedVertices"/>'s body, inside the scopes its wrapper opens (NifLinkLaw).</summary>
    Private Function ComputeBakedVerticesEnElAmbito(state As BakeState,                                           destNif As Nifcontent_Class_Manolo,                                           clonedOrigShape As INiShape,                                           facebonesNif As Nifcontent_Class_Manolo,                                           facebonesShape As INiShape,                                           chargenTriPath As String,                                           raceMorphTriPath As String,                                           ByRef informe As InformeDelHorneado) As List(Of System.Numerics.Vector3)
        If state Is Nothing OrElse destNif Is Nothing OrElse clonedOrigShape Is Nothing OrElse facebonesNif Is Nothing OrElse facebonesShape Is Nothing Then
            RegistrarSinHornear(state, clonedOrigShape, informe, MotivoSinHornear.SinAparear, "an input of the bake is missing (state, plain NIF or shape, _faceBones NIF or shape)")
            Return Nothing
        End If

        Dim modelo = PrepararModeloDeOrigen(state, facebonesNif, facebonesShape, chargenTriPath, raceMorphTriPath)
        Dim forma = FormaDelCk(state, modelo, destNif, clonedOrigShape, facebonesNif, facebonesShape, informe)
        If forma Is Nothing Then Return Nothing
        Dim baked = VerticesDelHorneado(state, clonedOrigShape, forma, informe)
        If baked Is Nothing Then Return Nothing

        ' Diagnóstico de fidelidad (--headfidelity). OFF por defecto ⇒ el bake no cambia.
        If HeadFidelityEnabled Then
            Try
                CollectHeadFidelity(state, forma, baked, If(clonedOrigShape.Name?.String, ""))
            Catch ex As Exception
            End Try
        End If
        Return baked
    End Function

    ''' <summary>Lo que <c>ApplyCustomizationRemap</c> (CK <c>0x142B7E7F0</c>) usa de UNA forma.
    ''' <list type="bullet">
    ''' <item>la posicion de origen de cada vertice (el <c>_faceBones</c> con los morphs: los halves de su bufer, <c>0x142B7E8E0..912</c>);</item>
    ''' <item>el registro de skin del origen (la skin del <c>_faceBones</c>) y el del destino: con <c>CustomizationRemapData</c> el del remap
    ''' (<c>r13 + 12 i</c>, <c>0x142B7E9AA..B2</c>), sin el, el que arma <c>CreateCustomizationRemap</c> (<c>0x142B7EB90</c>); cuatro ranuras por
    ''' vertice (cuatro halves y cuatro bytes, <c>0x142B822E0</c>);</item>
    ''' <item>los huesos de la UNICA paleta, la del origen (<c>0x142B7E854</c> -&gt; <c>0x142B81F90</c>; con remap no se arma la del destino,
    ''' <c>0x142B7E859..873</c>, y el segundo blend usa la del origen, <c>0x142B7E9A5..B5</c>): los de la skin del <c>_faceBones</c> en su
    ''' orden y despues los que se le anexan (<c>0x142B864D0</c>), con su mundo en la escena del modelo A y su BoneData;</item>
    ''' <item>el arreglo de escala de la skin como lo deja el exportador; la traslacion de mundo de la geometria de origen.</item>
    ''' </list></summary>
    Private NotInheritable Class FormaDelHorneado
        Public Posiciones As List(Of System.Numerics.Vector3)
        Public PesosOrigen As System.Half()
        Public HuesosOrigen As Byte()
        Public PesosDestino As System.Half()
        Public HuesosDestino As Byte()
        ''' <summary>Los nombres de los huesos propios de la skin del origen (el arreglo se construye sobre estos, CK <c>0x140A92960</c>).</summary>
        Public NombresDelOrigen As String()
        Public ReadOnly Mundos As New List(Of Transform_Class)
        Public ReadOnly BoneData As New List(Of Transform_Class)
        ''' <summary>La forma trae <c>CustomizationRemapNewBonesData</c> con registros: el exportador deja la skin SIN arreglo.</summary>
        Public ConHuesosNuevos As Boolean
        Public Arreglo As BoneScaleArray.EntradaDeEscala()
        Public Traslacion As System.Numerics.Vector3
        Public Paleta As Vector128(Of Single)()
    End Class

    ''' <summary>Largo de un registro de <c>CustomizationRemapNewBonesData</c>: el nombre (0x80), la esfera (0x10) y el NiTransform (0x40)
    ''' (CK <c>0x142B7E5AB..5C9</c>: largo / 0xD0, con resto: «invalid extradata size», sin huesos nuevos).</summary>
    Private Const LargoDelHuesoNuevo As Integer = &HD0

    ''' <summary>La <see cref="FormaDelHorneado"/> de un par (plana, <c>_faceBones</c>), o Nothing si el CK no la hornea (ver
    ''' <see cref="ComputeBakedVertices"/>).</summary>
    Private Function FormaDelCk(state As BakeState, modelo As ModeloDeOrigen,
                                destNif As Nifcontent_Class_Manolo, clonedOrigShape As INiShape,
                                facebonesNif As Nifcontent_Class_Manolo, facebonesShape As INiShape,
                                ByRef informe As InformeDelHorneado) As FormaDelHorneado
        ' pre-S7 paso 12g (rev12-09): a parent index of a cloth hkaSkeleton outside [-1, n): nothing of the scene of model A is defined, and
        ' every shape reads it (CkTelaDelModeloA.InstanciarLaTela)
        If modelo.EscenaNoDefinida IsNot Nothing Then
            RegistrarSinHornear(state, clonedOrigShape, informe, MotivoSinHornear.TelaConMemoriaNoDefinida, modelo.EscenaNoDefinida)
            Return Nothing
        End If
        Dim fw As New NifRenderableShape(facebonesNif, facebonesShape, 0)
        Dim fBones = fw.ShapeBones.ToArray()
        Dim fData = fw.ShapeBoneTransforms.ToArray()
        If fBones.Length = 0 OrElse fBones.Length <> fData.Length Then
            RegistrarSinHornear(state, clonedOrigShape, informe, MotivoSinHornear.SinAparear, $"the _faceBones skin has {fBones.Length} bone(s) and {fData.Length} BoneData record(s)")
            Return Nothing
        End If
        Dim fGeom = ShapeGeometryFactory.[For](facebonesShape, facebonesNif)
        Dim fSkin = fGeom.GetSkinning()
        Dim posiciones = fGeom.GetVertexPositions().ToList()
        Dim vCount = posiciones.Count
        ' El exportador aparea por dato y por cantidad de vertices (CK 0x140AA8BCD..F3); el registro tiene cuatro ranuras (CK 0x142B822E0).
        Dim vPlano = ShapeGeometryFactory.[For](clonedOrigShape, destNif).VertexCount
        If vPlano <> vCount Then
            RegistrarSinHornear(state, clonedOrigShape, informe, MotivoSinHornear.SinAparear, $"the plain shape has {vPlano} vertices and the _faceBones shape {vCount}")
            Return Nothing
        End If
        If fSkin.WeightsPerVertex <> 4 OrElse fSkin.VertexCount <> vCount Then
            RegistrarSinHornear(state, clonedOrigShape, informe, MotivoSinHornear.SinAparear, $"the _faceBones skin record has {fSkin.WeightsPerVertex} slot(s) for {fSkin.VertexCount} vertices")
            Return Nothing
        End If

        Dim f As New FormaDelHorneado With {
            .Posiciones = posiciones,
            .PesosOrigen = fSkin.BoneWeights,
            .HuesosOrigen = fSkin.BoneIndices,
            .NombresDelOrigen = fBones.Select(Function(b) If(b?.Name?.String, "")).ToArray()
        }
        ' Los huesos propios de la skin del origen: su mundo en la escena del modelo A y su BoneData (el del `_faceBones`).
        For k = 0 To fBones.Length - 1
            If PaletaConTelaNoDefinida(state, clonedOrigShape, informe, f.NombresDelOrigen(k), modelo) Then Return Nothing
            f.Mundos.Add(If(MundoDelModeloA(f.NombresDelOrigen(k), fBones(k), modelo, facebonesNif), New Transform_Class()))
            f.BoneData.Add(fData(k))
        Next

        Dim remap = ExtraDataBinario(facebonesNif, facebonesShape, "CustomizationRemapData")
        If remap IsNot Nothing Then
            ' CK 0x142B7E460: 12 bytes por vertice. Con otro largo el CK solo avisa («Customization remap extra data size mismatch»,
            ' CK 0x142B7E486..4AB) y sigue: lee r13 + 12 i para i < n (CK 0x142B7E9AA..B2). Mas largo: hornea con los primeros 12 n bytes.
            ' Mas corto: lee fuera del bloque, memoria que el CK no define: no se hornea, con aviso (decision del usuario rev12-04, 14-dic).
            If remap.Length <> 12 * vCount Then
                informe.RemapDeLargoDistinto = True
                Dim npcR = state.NpcFormID, shR = If(clonedOrigShape.Name?.String, ""), lR = remap.Length, eR = 12 * vCount
                Logger.LogLazy(Function() $"[FACEGEN-CK] npc=0x{npcR:X8} shape='{shR}': Customization remap extra data size mismatch ({lR} bytes, {eR} expected)")
                If remap.Length < 12 * vCount Then
                    RegistrarSinHornear(state, clonedOrigShape, informe, MotivoSinHornear.RemapMasCortoQueLosVertices,
                                        $"CustomizationRemapData has {remap.Length} bytes for {vCount} vertices; the CK would read past it")
                    Return Nothing
                End If
            End If
            ' CK 0x142B7E540: los huesos de CustomizationRemapNewBonesData se buscan por nombre en la escena del modelo A (CK 0x142B7E670..68D) y
            ' se anexan a la skin del origen con el BoneData del registro (+0x90, CK 0x142B7E6DC..6ED -> CK 0x142B87150; CK 0x142B7E731..740 -> CK 0x142B864D0)
            Dim nuevos = ExtraDataBinario(facebonesNif, facebonesShape, "CustomizationRemapNewBonesData")
            If nuevos IsNot Nothing AndAlso nuevos.Length > 0 AndAlso nuevos.Length Mod LargoDelHuesoNuevo = 0 Then
                For e = 0 To nuevos.Length \ LargoDelHuesoNuevo - 1
                    Dim o = e * LargoDelHuesoNuevo
                    Dim fin = Array.IndexOf(nuevos, CByte(0), o, &H80)
                    Dim nombre = System.Text.Encoding.Latin1.GetString(nuevos, o, If(fin < 0, &H80, fin - o))
                    If PaletaConTelaNoDefinida(state, clonedOrigShape, informe, nombre, modelo) Then Return Nothing
                    Dim mundo = MundoDelModeloA(nombre, Nothing, modelo, facebonesNif)
                    If mundo Is Nothing Then                                        ' CK 0x142B7E6F4..714: baking aborted
                        RegistrarSinHornear(state, clonedOrigShape, informe, MotivoSinHornear.HuesoNuevoFueraDeLaEscena,
                                            $"Bone '{nombre}' missing from '{If(facebonesShape.Name?.String, "")}' - baking aborted")
                        Return Nothing
                    End If
                    f.Mundos.Add(mundo)
                    f.BoneData.Add(NiTransformDeMemoria(nuevos, o + &H90))
                Next
                ' CK 0x140AA8C39..54: con la bandera, el constructor del arreglo con el mapa nulo (p4 = 0 del bake, CK 0x140AB42DE): la skin, sin arreglo
                f.ConHuesosNuevos = True
            End If
            f.PesosDestino = New System.Half(4 * vCount - 1) {}
            f.HuesosDestino = New Byte(4 * vCount - 1) {}
            For i = 0 To vCount - 1
                For s = 0 To 3
                    f.PesosDestino(4 * i + s) = BitConverter.Int16BitsToHalf(BitConverter.ToInt16(remap, 12 * i + 2 * s))
                    f.HuesosDestino(4 * i + s) = remap(12 * i + 8 + s)
                Next
            Next
        Else
            Dim detalleR As String = Nothing
            Dim motivoR = RemapCreado(f, modelo, destNif, clonedOrigShape, facebonesNif, vCount, detalleR)
            If motivoR <> MotivoSinHornear.Ninguno Then                             ' CK 0x140AA8C96..9D: sin remap, el exportador no hornea
                RegistrarSinHornear(state, clonedOrigShape, informe, motivoR, detalleR)
                Return Nothing
            End If
        End If

        ' El arreglo de la skin del origen como lo deja el bake: el pase NNAM del modelo A le da a cada geometria con skin el mapa de peso
        ' (CK 0x140AB414E -> CK 0x140A92310 -> CK 0x140AAFAB0 -> el constructor CK 0x140A92960, sobre los huesos propios de la skin; sin NNAM ni sculpt
        ' para una head part, re_paso12.md §2.1) y el exportador lo vuelve a construir con el mapa nulo para las formas con huesos nuevos.
        ' Sin CustomizationRemapData, CreateCustomizationRemap anexa huesos y no toca el arreglo: sus entradas quedan solo para los huesos
        ' propios (el CK lee mas alla del arreglo para los anexados, 0x142B7719A..1AA: memoria no definida; la app no les da entrada).
        f.Arreglo = If(f.ConHuesosNuevos OrElse modelo.SinArregloDePeso, Nothing, ArregloDelPeso(state, f))
        If f.Arreglo IsNot Nothing AndAlso f.Mundos.Count > f.Arreglo.Length Then
            RegistrarSinHornear(state, clonedOrigShape, informe, MotivoSinHornear.ArregloMasCortoQueLaPaleta,
                                $"the palette has {f.Mundos.Count} bones and the skin's scale array {f.Arreglo.Length} entries; the CK would read past the array (0x142B7719A..1AA)")
            Return Nothing
        End If
        ' La traslacion de mundo de la geometria de origen en la escena del modelo A ([geo+0xA0], CK 0x142B821CA..D8).
        f.Traslacion = Transform_Class.GetGlobalTransform(facebonesShape, facebonesNif).Translation
        f.Paleta = PaletaDeLaForma(f, f.Arreglo)
        Return f
    End Function

    ''' <summary><c>CreateCustomizationRemap</c> (CK <c>0x142B7EB90</c>), la rama del exportador sin <c>CustomizationRemapData</c>
    ''' (<c>0x140AA8C69..CA8</c>): por hueso de la skin del destino, su indice en la paleta del origen por nombre — un hueso propio del
    ''' origen (<c>0x142B7ED12..7B</c>), uno ya anexado (<c>0x142B7ED85..E08</c>), o el que se busca en la escena del modelo A
    ''' (<c>0x142B7EF01..F16</c>) y se anexa con el BoneData del DESTINO (<c>0x142B7EF64..F176</c>); si no esta, el remap falla
    ''' (<c>0x142B7F25F..27E</c>). El registro: los cuatro pesos half del destino (<c>0x142B7F255..259</c>) y sus cuatro indices traducidos
    ''' (<c>0x142B7F2C0..31A</c>). False si falla.</summary>
    Private Function RemapCreado(f As FormaDelHorneado, modelo As ModeloDeOrigen, destNif As Nifcontent_Class_Manolo, clonedOrigShape As INiShape,
                                 facebonesNif As Nifcontent_Class_Manolo, vCount As Integer, ByRef detalle As String) As MotivoSinHornear
        Dim dw As New NifRenderableShape(destNif, clonedOrigShape, 0)
        Dim dBones = dw.ShapeBones.ToArray()
        Dim dData = dw.ShapeBoneTransforms.ToArray()
        Dim dSkin = ShapeGeometryFactory.[For](clonedOrigShape, destNif).GetSkinning()
        If dBones.Length = 0 OrElse dBones.Length <> dData.Length OrElse dSkin.WeightsPerVertex <> 4 OrElse dSkin.VertexCount <> vCount Then
            detalle = $"the plain skin has {dBones.Length} bone(s), {dData.Length} BoneData record(s), {dSkin.WeightsPerVertex} slot(s) for {dSkin.VertexCount} vertices"
            Return MotivoSinHornear.SinAparear
        End If
        ' pre-S7 paso 12g (rev12-10): the CK counts the destination's bones in a byte too (CK 0x142B7F1C5..1D3: inc dl; movzx ebx, dl; cmp ebx,
        ' the count): with 256 or more the counter wraps and the loop never leaves
        If dBones.Length >= 256 Then
            detalle = $"the plain skin has {dBones.Length} bones: CreateCustomizationRemap counts them in a byte (CK 0x142B7F1C5..1D3) and never ends"
            Return MotivoSinHornear.ElCkNoTermina
        End If
        Dim anexados As New List(Of String)
        Dim indice(dBones.Length - 1) As Integer
        For i = 0 To dBones.Length - 1
            Dim nombre = If(dBones(i)?.Name?.String, "")
            ' the index as the CK counts it, in ONE BYTE (CkBakeVertex.IndiceDelRemapCreado, CK 0x142B7ED0A..F1AB; re_paso12.md §8.2)
            Dim r = CkBakeVertex.IndiceDelRemapCreado(nombre, f.NombresDelOrigen, anexados)
            Select Case r.Resultado
                Case CkBakeVertex.ResultadoDelIndiceDelRemap.NoTermina
                    detalle = $"bone '{nombre}': CreateCustomizationRemap's byte counter wraps without finding it (256 or more bones, CK 0x142B7ED6D..77 / 0x142B7EDF2..FC) and never ends"
                    Return MotivoSinHornear.ElCkNoTermina
                Case CkBakeVertex.ResultadoDelIndiceDelRemap.Nuevo
                    detalle = DetalleDeTelaNoDefinida(nombre, modelo)            ' pre-S7 paso 12f
                    If detalle IsNot Nothing Then Return MotivoSinHornear.TelaConMemoriaNoDefinida
                    Dim mundo = MundoDelModeloA(nombre, Nothing, modelo, facebonesNif)
                    If mundo Is Nothing Then
                        detalle = $"Unable to find bone {nombre} in facebones nif. Chargen bake will fail"
                        Return MotivoSinHornear.HuesoSinEncontrarEnFaceBones
                    End If
                    anexados.Add(nombre)                                         ' CK 0x142B7EF3F
                    f.Mundos.Add(mundo)
                    f.BoneData.Add(dData(i))
                    If r.Indice = 255 Then                                       ' CK 0x142B7F186..1AB: only warns, and writes 255
                        Dim nm = nombre
                        Logger.LogLazy(Function() $"[FACEGEN-CK] CreateCustomizationRemap : failed to find matching bone in destination skin and failed adding to new list : {nm}")
                    End If
            End Select
            indice(i) = r.Indice
        Next
        f.PesosDestino = New System.Half(4 * vCount - 1) {}
        f.HuesosDestino = New Byte(4 * vCount - 1) {}
        For s = 0 To 4 * vCount - 1
            f.PesosDestino(s) = dSkin.BoneWeights(s)
            Dim b = CInt(dSkin.BoneIndices(s))
            If b >= indice.Length Then                                              ' CK 0x142B7F2C9..2E6: avisa y lee la tabla mas alla (rev12-04)
                detalle = $"CreateCustomizationRemap : invalid index in destination buffer. (vertex {s \ 4}, slot {s Mod 4}: bone {b} of {indice.Length})"
                Return MotivoSinHornear.IndiceFueraDeLaSkinDelDestino
            End If
            f.HuesosDestino(s) = CByte(indice(b))
        Next
        Return MotivoSinHornear.Ninguno
    End Function

    ''' <summary>El arreglo de escala de la skin del origen por la ley (<see cref="BoneScaleArray.Construir"/>, el constructor del CK
    ''' <c>0x140A92960</c> = el del juego FO4 <c>0x140652550</c>) sobre sus huesos propios, con el mapa de peso del bake y sin NNAM ni sculpt.</summary>
    Private Function ArregloDelPeso(state As BakeState, f As FormaDelHorneado) As BoneScaleArray.EntradaDeEscala()
        Return BoneScaleArray.Construir(f.NombresDelOrigen, MapaDePesoDelHorneado(state.NpcData?.Record, state.Race, state.IsFemale), Nothing, Nothing)
    End Function

    ''' <summary>La paleta del bake de la forma con <paramref name="arreglo"/>: cuatro filas por hueso de la paleta
    ''' (<see cref="CkBakeVertex.PaletaDelHorneado"/>); un hueso sin entrada del arreglo (sin arreglo, o un hueso anexado) va sin ella.</summary>
    Private Function PaletaDeLaForma(f As FormaDelHorneado, arreglo As BoneScaleArray.EntradaDeEscala()) As Vector128(Of Single)()
        Dim n = f.Mundos.Count
        Dim p(4 * n - 1) As Vector128(Of Single)
        For k = 0 To n - 1
            Dim e As BoneScaleArray.EntradaDeEscala? = Nothing
            If arreglo IsNot Nothing AndAlso k < arreglo.Length Then e = arreglo(k)
            Array.Copy(CkBakeVertex.PaletaDelHorneado(f.Mundos(k), f.BoneData(k), e, f.Traslacion), 0, p, 4 * k, 4)
        Next
        Return p
    End Function

    ''' <summary>Los vertices horneados de la forma: <see cref="CkBakeVertex.VerticeDelHorneado"/> por vertice (CK <c>0x142B7E8E0..9F0</c>), la
    ''' posicion de origen como los tres halves de su bufer, el registro del origen y la paleta, y el registro del destino con la MISMA
    ''' paleta. Nothing si un registro nombra, en una ranura que pesa, un hueso fuera de la paleta (el CK leeria fuera de ella:
    ''' <c>0x142B822E0</c> no acota).</summary>
    Private Function VerticesDelHorneado(state As BakeState, forma As INiShape, f As FormaDelHorneado, ByRef informe As InformeDelHorneado) As List(Of System.Numerics.Vector3)
        Dim n = f.Posiciones.Count
        Dim nHuesos = f.Mundos.Count
        For i = 0 To n - 1
            For Each reg In {(f.PesosOrigen, f.HuesosOrigen, "source"), (f.PesosDestino, f.HuesosDestino, "remap")}
                Dim k = CkBakeVertex.RanuraFueraDeLaPaleta(reg.Item1, reg.Item2, 4 * i, nHuesos)
                If k >= 0 Then
                    RegistrarSinHornear(state, forma, informe, MotivoSinHornear.IndiceFueraDeLaPaleta,
                                        $"vertex {i}, {reg.Item3} record slot {k}: bone {reg.Item2(4 * i + k)} of a palette of {nHuesos}; the CK would read past it")
                    Return Nothing
                End If
            Next
        Next
        Dim r As New List(Of System.Numerics.Vector3)(n)
        For i = 0 To n - 1
            Dim p = f.Posiciones(i)
            r.Add(CkBakeVertex.VerticeDelHorneado(CType(p.X, System.Half), CType(p.Y, System.Half), CType(p.Z, System.Half),
                                                  f.PesosOrigen, f.HuesosOrigen, 4 * i, f.Paleta,
                                                  f.PesosDestino, f.HuesosDestino, 4 * i, f.Paleta))
        Next
        Return r
    End Function

    ''' <summary>El mundo de un hueso en la escena del modelo A del bake, por nombre: el esqueleto de cara (con la pose FMRS en su capa
    ''' Morph), si no el de cuerpo, si no el nodo del propio NIF <c>_faceBones</c> (<paramref name="nodo"/>, o el primero con ese nombre).
    ''' Es el GET por nombre de la escena del CK (<c>vt[0x180]</c>, <c>0x142B7E686</c> / <c>0x142B7EF0A</c>) y la resolucion de los huesos
    ''' propios de la skin. Nothing si no esta.</summary>
    Private Function MundoDelModeloA(nombre As String, nodo As NiNode, modelo As ModeloDeOrigen, facebonesNif As Nifcontent_Class_Manolo) As Transform_Class
        If Not String.IsNullOrEmpty(nombre) Then
            For Each sk In {modelo.FaceSkel, modelo.BodySkel}
                If sk Is Nothing OrElse Not sk.HasSkeleton Then Continue For
                Dim hb As HierarchiBone_class = Nothing
                If sk.SkeletonDictionary.TryGetValue(nombre, hb) AndAlso hb IsNot Nothing Then Return hb.GetGlobalTransform
            Next
        End If
        If nodo Is Nothing AndAlso Not String.IsNullOrEmpty(nombre) Then
            nodo = facebonesNif.Blocks.OfType(Of NiNode)().FirstOrDefault(Function(b) String.Equals(b.Name?.String, nombre, StringComparison.OrdinalIgnoreCase))
        End If
        Return If(nodo Is Nothing, Nothing, Transform_Class.GetGlobalTransform(nodo, facebonesNif))
    End Function

    ''' <summary>pre-S7 paso 12f: the detail of a bone of the palette whose node in the scene of model A the CK does not define
    ''' (<see cref="TelaNoDefinida"/>); Nothing when it is defined.</summary>
    Private Function DetalleDeTelaNoDefinida(nombre As String, modelo As ModeloDeOrigen) As String
        Dim m = TelaNoDefinida(nombre, modelo)
        Return If(m Is Nothing, Nothing, $"bone '{nombre}' of the palette: {m}")
    End Function

    ''' <summary>pre-S7 paso 12f: True (and the shape registered as not baked, <see cref="MotivoSinHornear.TelaConMemoriaNoDefinida"/>) when the
    ''' bone <paramref name="nombre"/> of the palette reads a node the cloth instancing leaves undefined.</summary>
    Private Function PaletaConTelaNoDefinida(state As BakeState, forma As INiShape, ByRef informe As InformeDelHorneado, nombre As String, modelo As ModeloDeOrigen) As Boolean
        Dim d = DetalleDeTelaNoDefinida(nombre, modelo)
        If d Is Nothing Then Return False
        RegistrarSinHornear(state, forma, informe, MotivoSinHornear.TelaConMemoriaNoDefinida, d)
        Return True
    End Function

    ''' <summary>Un NiTransform de Fallout 4 como esta en memoria (las tres filas de 4 floats con su carril w, la traslacion y la escala; el
    ''' formato del registro de <c>CustomizationRemapNewBonesData</c> en <c>+0x90</c>, que CK <c>0x142B87150</c> copia al BoneData). El carril w
    ''' de las filas es relleno (0 en los 355 registros del corpus, re_paso12.md §3) y la app no lo lleva.</summary>
    Private Function NiTransformDeMemoria(b As Byte(), o As Integer) As Transform_Class
        Dim fl = Function(d As Integer) BitConverter.ToSingle(b, o + d)
        Return New Transform_Class With {
            .Rotation = New Structs.Matrix33 With {.M11 = fl(&H0), .M12 = fl(&H4), .M13 = fl(&H8),
                                           .M21 = fl(&H10), .M22 = fl(&H14), .M23 = fl(&H18),
                                           .M31 = fl(&H20), .M32 = fl(&H24), .M33 = fl(&H28)},
            .Translation = New System.Numerics.Vector3(fl(&H30), fl(&H34), fl(&H38)),
            .Scale = fl(&H3C)
        }
    End Function

    ''' <summary>Una fila del diagnóstico de fidelidad (ver <see cref="CollectHeadFidelity"/>).</summary>
    Public Class HeadFidelityRow
        Public Property NpcFormID As UInteger
        Public Property ShapeName As String = ""
        ''' <summary>La forma trae <c>CustomizationRemapNewBonesData</c> ⇒ el exportador del CK deja su skin SIN arreglo y el peso no se
        ''' hornea ⇒ es donde puede haber divergencia.</summary>
        Public Property HasRemapFlag As Boolean
        Public Property VertexCount As Integer
        Public Property MaxD As Double
        Public Property Rms As Double
        ''' <summary>Vértices con peso en UN solo hueso del registro del destino. Si dominan, la corrección es POR HUESO y no hace falta
        ''' ningún canal per-vértice.</summary>
        Public Property SingleBoneVerts As Integer
        Public Property MultiBoneVerts As Integer
    End Class

    ''' <summary>OFF por defecto. Lo enciende el CLI (<c>--headfidelity</c>). NO altera nada de lo que el bake escribe — sólo mide.</summary>
    Public HeadFidelityEnabled As Boolean = False
    Private ReadOnly _headFidelityRows As New List(Of HeadFidelityRow)
    Private ReadOnly _headFidelityLock As New Object()

    ''' <summary>Devuelve una copia de las filas acumuladas.</summary>
    Public Function GetHeadFidelityRows() As List(Of HeadFidelityRow)
        SyncLock _headFidelityLock
            Return _headFidelityRows.ToList()
        End SyncLock
    End Function

    ''' <summary>Diagnostico de fidelidad (<c>--headfidelity</c>): por forma, cuanto se aparta lo que DIBUJA EL JUEGO (la forma plana horneada
    ''' re-skineada con el peso vivo) de lo que el bake del CK dejo (la misma forma con la paleta con que se horneo):
    ''' <code>
    '''   juego = SkinBlend(v_horneado, registro del destino, paleta con el arreglo del peso)
    '''   bake  = SkinBlend(v_horneado, registro del destino, paleta del bake)
    ''' </code>
    ''' Las dos paletas salen de la misma sede (<see cref="PaletaDeLaForma"/>) y difieren SOLO en el arreglo: la del bake lleva el que deja el
    ''' exportador (ninguno con <c>CustomizationRemapNewBonesData</c>, <c>0x140AA8C39..54</c>); la viva, el del pase de peso sin ese reseteo
    ''' (el motor le da el peso a la cabeza tenga o no la bandera: la bandera solo decide si el CK lo HORNEA).
    ''' <para>AUTOCHEQUEO: en las formas sin esa bandera las dos paletas son identicas, asi que tiene que dar 0 EXACTO; si da distinto, lo que
    ''' esta mal es la medicion, no el bake.</para></summary>
    Private Sub CollectHeadFidelity(state As BakeState, f As FormaDelHorneado, baked As List(Of System.Numerics.Vector3), shapeName As String)
        Dim n = baked.Count
        If n = 0 Then Return
        Dim viva = If(f.ConHuesosNuevos, PaletaDeLaForma(f, ArregloDelPeso(state, f)), f.Paleta)
        Dim ssq As Double = 0, mx As Double = 0, nUsed As Integer = 0, nSingle As Integer = 0, nMulti As Integer = 0
        For i = 0 To n - 1
            Dim nb = 0
            For s = 0 To 3
                If CSng(f.PesosDestino(4 * i + s)) > 0.0F Then nb += 1
            Next
            If nb <= 1 Then nSingle += 1 Else nMulti += 1
            Dim v = Vector128.Create(baked(i).X, baked(i).Y, baked(i).Z, 1.0F)
            Dim juego = CkBakeVertex.SkinBlend(v, f.PesosDestino, f.HuesosDestino, 4 * i, viva, False)
            Dim bake = CkBakeVertex.SkinBlend(v, f.PesosDestino, f.HuesosDestino, 4 * i, f.Paleta, False)
            Dim dx = CDbl(juego.GetElement(0)) - bake.GetElement(0), dy = CDbl(juego.GetElement(1)) - bake.GetElement(1), dz = CDbl(juego.GetElement(2)) - bake.GetElement(2)
            Dim d = Math.Sqrt(dx * dx + dy * dy + dz * dz)
            If Double.IsNaN(d) Then Continue For
            ssq += d * d : nUsed += 1
            If d > mx Then mx = d
        Next
        Dim row As New HeadFidelityRow With {
            .NpcFormID = state.NpcFormID,
            .ShapeName = shapeName,
            .HasRemapFlag = f.ConHuesosNuevos,
            .VertexCount = n,
            .MaxD = mx,
            .Rms = If(nUsed > 0, Math.Sqrt(ssq / nUsed), 0.0),
            .SingleBoneVerts = nSingle,
            .MultiBoneVerts = nMulti
        }
        SyncLock _headFidelityLock
            _headFidelityRows.Add(row)
        End SyncLock
    End Sub

    ''' <summary>SYNC: RENDER == BAKE — lado BAKE. Aplica los morphs de vértice del `.tri` (chargen, y en
    ''' SSE también el de raza) al array de vértices del shape IN PLACE, usando el MISMO plan que arma el
    ''' render: <c>NpcMorphResolver.BuildFaceMorphPlan</c>. Ése es el único builder y no debe duplicarse acá;
    ''' un segundo camino de morph rompe WYSIWYG en silencio. Ver 00-reglas-dos-juegos-y-render-bake.md §1.
    ''' <para>Es <c>Friend</c> para que el bake de SSE —que no tiene rig <c>_faceBones</c> y por eso nunca
    ''' entra a <see cref="BakeShape"/>— pueda morphear el shape clonado directo. FO4 llega por
    ''' <see cref="PrepararModeloDeOrigen"/>. No-op si el HDPT no declara tri de chargen o si el plan
    ''' no tiene canales que apliquen.</para></summary>
    Friend Sub ApplyChargenMorphsInPlace(nif As Nifcontent_Class_Manolo,
                                           shape As INiShape,
                                           chargenTriPath As String,
                                           raceMorphTriPath As String,
                                           state As BakeState,
                                           Optional headMeshTriPath As String = Nothing)
        Dim isSse = state.NpcData IsNot Nothing AndAlso state.NpcData.Game = Config_App.Game_Enum.Skyrim

        ' ⛔ SYNC: RENDER == BAKE. El resolver de runtime mergea el tri de morphs de raza (HDPT NAM0=0) CON el de
        ' chargen (NAM0=2) en UN solo TriHead, y el bake TIENE que hacer lo mismo en SSE o pierde en silencio el
        ' morph facial de la raza: el plan lo aplica por EditorID de RACE a peso 1, pero ese morph vive SOLO en el
        ' tri de raza, asi que con un TriHead de solo chargen el canal queda en no-op. Por eso el render en vivo
        ' se veia bien y el NIF horneado no.
        ' FO4 se queda solo con chargen (validado byte-exacto contra el CK): su plan pide nombres de sculpt que
        ' viven todos en el tri de chargen, y el merge del render solo agrega morphs de expresion sin usar.
        ' La geometria se toma al principio para que su cantidad de vertices maneje el redirect del .tri de High
        ' Poly Head y se reuse al escribir el morph.
        Dim geom = ShapeGeometryFactory.[For](shape, nif)
        Dim shapeVerts = geom.VertexCount

        Dim triHead As TriHeadFile
        If isSse Then
            ' SSE merges race (NAM0=0) + chargen (NAM0=2) + the head MESH tri (SkinnyMorph weight morph). The
            ' mesh tri is per-part and RACE-AWARE by construction: headMeshTriPath is ChangeExtension of THIS
            ' head-part's own mesh (femalehead / ...argonian / ...khajiit / hairNN — each ships its own SkinnyMorph
            ' at its own vertex count), so no race table or vertex-count gate is needed.
            '
            ' HPH redirect — the SAME resolver the live render calls (NpcMorphResolver.ResolveHphHeadPartTriPath), so
            ' render == bake by construction (regla de oro). Opt-in + SSE-gated; returns each record path unchanged
            ' unless it's missing/wrong-topology/empty for a known HPH part (e.g. brows, whose HDPT ships only NAM0=1).
            Dim vertsOf As Func(Of String, Integer) = Function(p)
                                                          Dim h = LoadHeadTriCached(p, state)
                                                          Return If(h Is Nothing, -1, CInt(h.NumVertices))
                                                      End Function
            Dim rRace = NpcMorphResolver.ResolveHphHeadPartTriPath(raceMorphTriPath, shapeVerts, NpcMorphResolver.HphTriSlot.Race, vertsOf)
            Dim rChargen = NpcMorphResolver.ResolveHphHeadPartTriPath(chargenTriPath, shapeVerts, NpcMorphResolver.HphTriSlot.Chargen, vertsOf)
            Dim rMesh = NpcMorphResolver.ResolveHphHeadPartTriPath(headMeshTriPath, shapeVerts, NpcMorphResolver.HphTriSlot.Mesh, vertsOf)
            triHead = LoadMergedHeadTri(rRace, rChargen, state, rMesh)
        Else
            triHead = LoadHeadTriCached(chargenTriPath, state)
        End If
        If triHead Is Nothing Then
            Return
        End If

        ' Single per-game morph plan — the SAME builder the live render calls (NpcMorphResolver.
        ' BuildFaceMorphPlan): FO4 = MSDK/MSDV+MPPI via RACE defs; SSE = race base + NAM9 + NAMA + RaceMenu.
        ' One path per game, no divergence between render and bake.
        ' Race base morph is looked up by the MORPH-race EditorID (RACE.NAM8 redirect: e.g. Dremora→DarkElf,
        ' every *Vampire→base race), not the actor's raw race — see RecordParsers.ResolveMorphRaceEditorId.
        Dim plan = NpcMorphResolver.BuildFaceMorphPlan(state.NpcData, triHead,
                                                       RecordParsers.ResolveMorphRaceEditorId(state.Race, state.PluginManager),
                                                       state.RaceMorphValueDefs, state.RaceMorphPresetDefs,
                                                       raceKeywordEditorIds:=RecordParsers.GetRaceKeywordEditorIds(state.Race, state.PluginManager),
                                                       shapeChargenTriPath:=chargenTriPath)
        If plan Is Nothing OrElse Not plan.HasMorphs Then Return

        Dim positionsFloat = geom.GetVertexPositions()
        Dim count = positionsFloat.Count
        If count = 0 Then Return
        Dim positionsDouble(count - 1) As Vector3d
        For i = 0 To count - 1
            positionsDouble(i) = New Vector3d(positionsFloat(i).X, positionsFloat(i).Y, positionsFloat(i).Z)
        Next
        ' The SSE actor-weight head/hair morph is now a normal channel INSIDE the plan (SkinnyMorph, added by
        ' BuildFaceMorphPlanFromNam9 from the merged head MESH tri) — no separate table pass. Render and bake
        ' therefore weight-morph through this single MorphEngine call, per-part and race-aware.
        Dim morphed = MorphEngine.ApplyChannelsToVertexArray(positionsDouble, plan)
        Dim outFloat As New List(Of System.Numerics.Vector3)(count)
        For i = 0 To count - 1
            outFloat.Add(New System.Numerics.Vector3(CSng(morphed(i).X), CSng(morphed(i).Y), CSng(morphed(i).Z)))
        Next
        ' VertexDesc (SSE): OJO al histórico. SetVertexPositions hacía HasVertices=True también en
        ' BSDynamicTriShape, encendiendo el atributo "Vertex" y DUPLICANDO las posiciones al buffer estático
        ' (VertSize 5→9 en el head). Una nota anterior lo dio por "diff cosmético" y era FALSO: con la posición
        ' en el estático el motor deja de leerla del array dinámico, que es donde escribe la animación facial
        ' ⇒ cara correcta pero CONGELADA, sin lip-sync ni expresiones (confirmado in-game 2026-07-11).
        ' Arreglado en la raíz (NiflySharp BSTriShape.SetVertexPositions: guard `is not BSDynamicTriShape`),
        ' así que aquí ya no hace falta nada. El estático SÍ debe seguir llevando el morph: FinalizeData llama
        ' a CalcDynamicData, que regenera el array dinámico A PARTIR de él — por eso escribir dynShape.Vertices
        ' directo no funciona (se machaca).
        geom.SetVertexPositions(outFloat)
    End Sub

    ''' <summary>Load+parse a head TriHead by mesh path, cached per-BakeState (Nothing is cached too so a
    ''' missing/broken path is not re-attempted for every shape). Returns Nothing on miss/parse-fail.</summary>
    Private Function LoadHeadTriCached(triPath As String, state As BakeState) As TriHeadFile
        If String.IsNullOrEmpty(triPath) Then Return Nothing
        Dim key = MeshPathHelpers.NormalizeMeshKey(triPath)
        Dim head As TriHeadFile = Nothing
        If state.TriHeadCache.TryGetValue(key, head) Then Return head
        head = ParseHeadTri(key)
        state.TriHeadCache(key) = head
        Return head
    End Function

    ''' <summary>Parse a TriHead from a normalized FilesDictionary key. Nothing on missing bytes / parse error.</summary>
    Private Function ParseHeadTri(normalizedKey As String) As TriHeadFile
        Dim bytes = FilesDictionary_class.GetBytes(normalizedKey)
        If bytes Is Nothing OrElse bytes.Length = 0 Then Return Nothing
        Try
            Dim head = TriHeadParser.ParseTriHeadFromBytes(bytes)
            ' SYNC: RENDER == BAKE — gemelo en NpcMorphResolver (parse del tri del render). El fix se
            ' aplica sobre el parse FRESCO y antes de cachear, para que los dos caminos vean los mismos deltas.
            ChargenMouthFix.MaybeApplyInPlace(normalizedKey, head)
            Return head
        Catch ex As Exception
            Return Nothing
        End Try
    End Function

    ''' <summary>⛔ SYNC: RENDER == BAKE, lado BAKE de la resolucion de <c>.tri</c>. Su gemelo es
    ''' <c>NpcMorphResolver.LoadTriForShape</c> y tiene que resolver IGUAL: primero el tri de raza (HDPT NAM0=0) y
    ''' despues el de chargen (NAM0=2), agregando solo los nombres que la raza no traiga (la raza gana las
    ''' colisiones).
    ''' <para>El merge se cachea por BakeState bajo una clave compuesta. El lado de raza se parsea FRESCO y no
    ''' desde la cache por path: mutarlo con los morphs de chargen corromperia un TriHead que se reusa en otro
    ''' lado. Si falta uno de los dos lados, cae al que este presente.</para></summary>
    ''' <remarks>Friend y no Private para que SseMorphReverseEngineer construya la MISMA base mergeada que usa el
    ''' bake: duplicarlo alla crearia una segunda fuente de verdad que se desincroniza en silencio.</remarks>
    Friend Function LoadMergedHeadTri(raceMorphTriPath As String, chargenTriPath As String, state As BakeState,
                                       Optional headMeshTriPath As String = Nothing) As TriHeadFile
        Dim raceKey = If(String.IsNullOrEmpty(raceMorphTriPath), "", MeshPathHelpers.NormalizeMeshKey(raceMorphTriPath))
        Dim chargenKey = If(String.IsNullOrEmpty(chargenTriPath), "", MeshPathHelpers.NormalizeMeshKey(chargenTriPath))
        Dim meshKey = If(String.IsNullOrEmpty(headMeshTriPath), "", MeshPathHelpers.NormalizeMeshKey(headMeshTriPath))
        Dim comboKey = "merged:" & raceKey & "|" & chargenKey & "|" & meshKey
        Dim merged As TriHeadFile = Nothing
        If state.TriHeadCache.TryGetValue(comboKey, merged) Then Return merged

        ' Parse ALL THREE sides FRESH (owned copies) so the merge base is never a shared per-path cache object —
        ' MergeChargenIntoRaceTriHead mutates its first arg, and folding into a shared TriHead would corrupt it for
        ' other consumers. Precedence race > chargen > mesh (add-if-absent). Merging the head MESH tri LAST is what
        ' brings "SkinnyMorph" (the actor-weight head/hair morph) into the plan's TriHead — the SAME source the live
        ' render picks up in LoadTriForShape. CRUCIAL for HAIR/hairline/beard parts: they have NO race/chargen tri
        ' at all, only their own mesh tri (hairNN.tri = a single SkinnyMorph), so the base ends up BEING that fresh
        ' mesh TriHead and the weight morph still applies. The comboKey includes meshKey so distinct meshes don't alias.
        ' Los tres lados se parsean FRESCOS. El motivo escrito era que `MergeChargenIntoRaceTriHead`
        ' mutaba su primer argumento — ya NO lo hace (pasó a copy-on-write con `ClonarParaMerge`), asi
        ' que este re-parseo por cada miss de `comboKey` es coste sin causa. Se CONSERVA igual: cambiarlo
        ' a un parse cacheado es una optimizacion que toca el camino del bake y hay que MEDIRLA, no
        ' deducirla. Lo que se arregla ahora es el comentario, que justificaba algo que ya no pasa.
        Dim raceHead As TriHeadFile = If(raceKey = "", Nothing, ParseHeadTri(raceKey))
        Dim chargenHead As TriHeadFile = If(chargenKey = "", Nothing, ParseHeadTri(chargenKey))
        Dim meshHead As TriHeadFile = If(meshKey = "", Nothing, ParseHeadTri(meshKey))
        Dim baseTri As TriHeadFile = raceHead
        NpcMorphResolver.MergeChargenIntoRaceTriHead(baseTri, chargenHead)
        NpcMorphResolver.MergeChargenIntoRaceTriHead(baseTri, meshHead)

        ' RaceMenu extended morphs — the SAME merge the live render does (NpcMorphResolver.LoadTriForShape).
        ' A .jslot custom morph names a morph that lives in an extended .tri mapped from the chargen tri by
        ' morphs.ini. Without merging them the bake would silently drop every extended slider while the render
        ' showed it, breaking render == bake.
        Dim catalog = NpcMorphResolver.SliderCatalog
        If catalog IsNot Nothing AndAlso Not String.IsNullOrEmpty(chargenTriPath) Then
            For Each extTriPath In catalog.GetExtendedMorphTris(chargenTriPath)
                Dim extHead = ParseHeadTri(MeshPathHelpers.NormalizeMeshKey(extTriPath))
                If extHead IsNot Nothing Then NpcMorphResolver.MergeChargenIntoRaceTriHead(baseTri, extHead)
            Next
        End If
        merged = baseTri
        state.TriHeadCache(comboKey) = merged
        Return merged
    End Function

    ''' <summary>Returns the union of bone names from the actor's face + body skeletons.
    ''' Used by the bake to drop source shapes that skin to bones outside this set
    ''' (e.g. MaleEyesGhoul.nif's GhoulTearDuct sub-shape, which skins to a custom
    ''' 'GhoulTearDuct' bone that no actor skeleton exposes — CK drops it for that reason).
    ''' Returns an empty (case-insensitive) HashSet if either skeleton load fails.</summary>
    Public Function GetActorBoneNames(state As BakeState) As HashSet(Of String)
        Dim names As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        If state Is Nothing Then Return names
        Try
            Dim faceSkel = LoadFaceSkeleton(state)
            If faceSkel IsNot Nothing AndAlso faceSkel.HasSkeleton Then
                For Each k In faceSkel.SkeletonDictionary.Keys
                    names.Add(k)
                Next
            End If
        Catch ex As Exception
        End Try
        Try
            Dim bodySkel = LoadBodySkeleton(state)
            If bodySkel IsNot Nothing AndAlso bodySkel.HasSkeleton Then
                For Each k In bodySkel.SkeletonDictionary.Keys
                    names.Add(k)
                Next
            End If
        Catch ex As Exception
        End Try
        Return names
    End Function

    ''' <summary>Los bytes del esqueleto se resuelven UNA vez por <see cref="BakeState"/> (= por NPC) y se
    ''' reusan para todas sus shapes. Antes cada shape volvía a pedirlos: con el bake de disco eso era
    ''' 2 lecturas × N shapes por NPC, y con el PREVIEW pasó a ser 2×N por cada tick de slider FMRS
    ''' (el provider re-hornea dentro de PipelineStep_Morphs). Sigue habiendo un <c>SkeletonInstance</c>
    ''' NUEVO por shape a propósito: la escena del modelo A de cada forma se arma desde el archivo (pre-S7 paso 12e: con la tela del pelo del
    ''' NPC, BakeState.TelaDelModeloA, creada en el esqueleto de cara por CrearLaTelaEnLaEscena).</summary>
    Private Function LoadFaceSkeleton(state As BakeState) As SkeletonInstance
        Dim bytes = state.FaceSkeletonBytes
        If bytes Is Nothing Then
            bytes = FaceSkeletonResolver.TryLoadFaceSkeletonBytes(state.RaceFormID, state.IsFemale, state.PluginManager)
            If bytes Is Nothing Then Return Nothing
            state.FaceSkeletonBytes = bytes
        End If
        Dim skel As New SkeletonInstance()
        If Not skel.LoadFromBytes(bytes) Then Return Nothing
        Return skel
    End Function

    Private Function LoadBodySkeleton(state As BakeState) As SkeletonInstance
        ' Body skel path comes from RACE.ANAM (FemaleSkeletonPath / MaleSkeletonPath).
        ' Misma razón que en LoadFaceSkeleton: la key se resuelve una vez por NPC.
        Dim key = state.BodySkeletonKey
        If key = "-" Then Return Nothing
        If key = "" Then
            Dim path = If(state.IsFemale, state.Race.FemaleSkeletalModel, state.Race.MaleSkeletalModel)
            If String.IsNullOrEmpty(path) Then path = If(state.IsFemale, state.Race.MaleSkeletalModel, state.Race.FemaleSkeletalModel)
            If String.IsNullOrEmpty(path) Then
                state.BodySkeletonKey = "-"
                Return Nothing
            End If
            key = MeshPathHelpers.NormalizeMeshKey(path)
            state.BodySkeletonKey = key
        End If
        Dim skel As New SkeletonInstance()
        If Not skel.LoadFromKey(key) Then Return Nothing
        Return skel
    End Function

End Module
