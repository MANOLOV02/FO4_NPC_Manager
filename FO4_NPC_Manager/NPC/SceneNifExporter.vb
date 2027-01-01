Imports FO4_Base_Library
Imports NiflySharp
Imports OpenTK.Mathematics

''' <summary>
''' Export the currently-rendered NPC scene (the live <see cref="PreviewModel.RenderableMesh"/> list) to a NIF
''' on disk. This is the build/bake/serialize domain logic of MainForm's
''' <c>ButtonSaveSceneNif_Click</c> — the handler keeps only the SaveFileDialog, the
''' default-name plumbing and the result MessageBoxes; everything that constructs the destination
''' NIF, bakes world-pose vertices via the per-vertex skin matrices, computes the normal/tangent/
''' bitangent transforms, runs the hair-zap vertex compaction (oldToNew remap) and serializes the
''' shapes lives here.
''' </summary>
Public NotInheritable Class SceneNifExporter

    Private Sub New()
    End Sub

    ''' <summary>Cantidad máxima de vértices que un shape puede tener y seguir siendo indexable por
    ''' los triángulos del NIF. <c>NiflySharp.Structs.Triangle</c> guarda V1/V2/V3 como
    ''' <c>UShort</c> ⇒ índices válidos 0..65535 ⇒ 65536 vértices. Por encima de esto el cast a
    ''' UShort trunca en silencio (wraparound) y la malla sale destrozada; no hay camino de
    ''' índices de 32 bits en este formato, así que el shape se falla explícitamente.</summary>
    Private Const MaxUShortIndexableVerts As Integer = 65536

    ''' <summary>Outcome of an <see cref="Export"/> call. Carries the counts + per-shape failure
    ''' text the UI needs to build its summary MessageBox, plus a distinct save-error message for
    ''' the case where <c>Save_As_Manolo</c> threw (so the UI can show the error-icon box and
    ''' early-return exactly as the original handler did).</summary>
    Public Structure ExportResult
        ''' <summary>Count of shapes successfully written into the destination NIF.</summary>
        Public ShapesWritten As Integer
        ''' <summary>Count of shapes that failed (clone failure, missing data, inconsistent zap
        ''' compaction, or a per-shape exception).</summary>
        Public ShapesFailed As Integer
        ''' <summary>Per-shape failure details, one line per failure (same text the original
        ''' handler accumulated).</summary>
        Public FailureDetails As String
        ''' <summary>Non-Nothing only when the final <c>Save_As_Manolo</c> threw; carries the
        ''' exception message so the UI can show the "Failed to write {path}" error box.</summary>
        Public SaveError As String
        ''' <summary>Count of skin shapes whose shader got the NPC's skin tone written into it.</summary>
        Public SkinToneWritten As Integer
        ''' <summary>Count of skin shapes where the tone could NOT be written because the shape's shader
        ''' type does not carry the field. No es un fallo del export — el shape se escribió igual — pero
        ''' TAMPOCO es silencio: el usuario pidió que el modelo matcheara y en esos shapes no matchea.</summary>
        Public SkinToneSkipped As Integer
        ''' <summary>Una línea por shape salteado, para el cuadro de la UI.</summary>
        Public SkinToneSkippedDetails As String
        ''' <summary>Non-Nothing sólo si el usuario pidió el locator del menú de carga y NO se pudo
        ''' escribir. El NIF se guarda igual (la geometría está bien), pero callarlo le vendería un
        ''' "Export OK" a un archivo que no cumple lo que la opción prometía.</summary>
        Public LoadScreenNodeError As String
        ''' <summary>Each written mesh with the name its shape got in the file (NombreUnicoDeExport), in the order written.</summary>
        Public Escritas As IReadOnlyList(Of (Malla As PreviewModel.RenderableMesh, Nombre As String))
        ''' <summary>Export Model assembled (rev-208): the notices of the assembly - a written shape whose place the file cannot hold as the view
        ''' draws it (two shapes that need one bone node at two worlds: the node keeps the first one's). The shapes are in the file; counted apart
        ''' from <see cref="ShapesFailed"/>, one line each in <see cref="ArmadoDetails"/>.</summary>
        Public ArmadoAvisos As Integer
        Public ArmadoDetails As String
        ''' <summary>Export Model skinned (user decision 22-dec-2026): the shapes whose Fallout 4 per-bone scale array (weight, NNAM, sculpt) was
        ''' baked into their vertices at rest (SkinningHelper.CorreccionDelArreglo) - the file at rest is the view, posed it is not the game's
        ''' live scale; one line each in <see cref="EscalaHorneadaDetails"/>.</summary>
        Public EscalaHorneada As Integer
        Public EscalaHorneadaDetails As String
        ''' <summary>User decision 22-dec-2026: the face's baked textures are not installed, so its shapes carry the game's textures the view resolved, without
        ''' the NPC's tints (or without its overlays); the notice's text. Nothing when the face points at its bake.</summary>
        Public CaraSinHornear As String
        ''' <summary>User decision 23-dec-2026: the face points at its installed bake, but the session changed its texture and that change is not baked; the
        ''' notice's text. Nothing for a face nobody edited.</summary>
        Public CaraEditada As String
        ''' <summary>The view shows an ability's shader on the actor (Nifcontent_Class_Manolo.ActorShader), which a NIF has no place for.</summary>
        Public ConShaderDeHabilidad As Boolean
    End Structure

    ''' <summary>THE APP'S RULE of the exported shape names (user decision 22-dec-2026; not the engine's: the game hangs one piece several times
    ''' - Mr. Handy's three arms, two copies of the lashes - and keeps their names, 0x14186F170 renames only a name ending in «|0»). Wardrobe
    ''' Manager, BodySlide and Outfit Studio keep shapes by name, so a repeated name shows one copy with the others drawn over it. The first copy
    ''' keeps its name; each next one takes " #2", " #3"... in the order the exporter writes them, the next number not yet written. Two names are
    ''' the same name without regard to case (rev-204): Wardrobe Manager resolves a project's shapes so (OSP_Clases, StringComparison.OrdinalIgnoreCase),
    ''' the most lenient of the readers the user named. <paramref name="escritos"/>: the names already written in this file, a set that compares
    ''' them so (<see cref="ComparadorDeNombres"/>).</summary>
    Public Shared ReadOnly ComparadorDeNombres As StringComparer = StringComparer.OrdinalIgnoreCase

    Public Shared Function NombreUnicoDeExport(nombre As String, escritos As HashSet(Of String)) As String
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode export-scene [export-unique-names]'s directed mutant: the names as before 22-dec-2026
        If NpcGateMutant.Activo("export-names-repeated") Then Return nombre
#End If
        If Not escritos.Contains(nombre) Then Return nombre
        Dim k = 2
        While escritos.Contains($"{nombre} #{k}")
            k += 1
        End While
        Return $"{nombre} #{k}"
    End Function

    ''' <summary>The notice of a written shape the view turns to the camera (RenderableMesh.TurnsToTheCamera), after its name.</summary>
    Friend Const QuedaQuieta As String = "turns to the camera in the view; the file keeps it still, facing as in its own NIF"

    ''' <summary>Export Model assembled: one written clone with the rest worlds the view places it with (SkinningHelper.MundosDeReposo, taken
    ''' from the mesh when the clone was written).</summary>
    Private NotInheritable Class PiezaExportada
        Public ReadOnly Clon As INiShape
        Public ReadOnly Nombre As String
        Public ReadOnly Huesos As IReadOnlyList(Of NiflySharp.Blocks.NiNode)
        Public ReadOnly Reposo As Transform_Class()
        Public ReadOnly GeometriaReposo As Matrix4d?
        Public Sub New(clon As INiShape, nombre As String, huesos As IReadOnlyList(Of NiflySharp.Blocks.NiNode), reposo As Transform_Class(), geometriaReposo As Matrix4d?)
            Me.Clon = clon : Me.Nombre = nombre : Me.Huesos = huesos : Me.Reposo = reposo : Me.GeometriaReposo = geometriaReposo
        End Sub
    End Class

    ''' <summary>Export Model assembled as the view (user decision 22-dec-2026; D-S5-21 «Export Model = what the view shows»). The clones keep
    ''' each source NIF's own nodes (NifFile.CloneShape copies the children of each source root, without the root and without the assembly the
    ''' view makes: a robot's pieces hung by their connect points, ConnectPointTreeLaw / NpcMountingResolver). The view draws each skin bone at
    ''' a rest world (SkinningHelper.MundosDeReposo with the Morph layer: the bind with the mount and the NPC's bone deformations, rev-202; the
    ''' seat's; or the drawn rest of a NIF-own bone) and each geometry without the file's skin at another. Here each skin bone's node of the
    ''' destination is set, top-down, to the local that gives it
    ''' that world in the file (the parent's world composed by the engine's law, Transform_Class.GetGlobalTransform), and each unskinned clone
    ''' (hung from the destination root) takes its geometry's world. A node the file already places there exactly is not written. The skins,
    ''' their bone data and the bind-space vertices stay as written. One node per name: two shapes that need it at two worlds is one notice line
    ''' (<paramref name="avisos"/>, apart from the failed shapes: the shape is written), the node keeps the first one's. One operation over the
    ''' destination, one scope (NifStaticState.Ambito: the walk writes transforms only, the tree it reads does not change).</summary>
    Private Shared Sub ArmarComoLaVista(destNif As Nifcontent_Class_Manolo, piezas As List(Of PiezaExportada),
                                        avisos As System.Text.StringBuilder, ByRef nAvisos As Integer)
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode export-scene [export-rest-world]'s directed mutant: the export before 22-dec-2026 (the files' own nodes)
        If NpcGateMutant.Activo("export-file-nodes") Then Return
#End If
        Using NifStaticState.Ambito(destNif)
        Dim objetivo As New Dictionary(Of NiflySharp.Blocks.NiNode, (Mundo As Transform_Class, Forma As String))(ReferenceEqualityComparer.Instance)
        For Each p In piezas
            If p.Clon.IsSkinned Then
                If p.Reposo Is Nothing Then
                    avisos.AppendLine($"{p.Nombre}: the view places none of its bones - its bone nodes stay the file's, not assembled as the view")
                    nAvisos += 1
                    Continue For
                End If
                For k = 0 To Math.Min(p.Reposo.Length, p.Huesos.Count) - 1
                    Dim nombre = p.Huesos(k)?.Name?.String
                    Dim nodo = If(nombre Is Nothing, Nothing, destNif.FindBlockByName(Of NiflySharp.Blocks.NiNode)(nombre))
                    If nodo Is Nothing OrElse p.Reposo(k) Is Nothing Then Continue For
                    Dim ya As (Mundo As Transform_Class, Forma As String) = Nothing
                    If Not objetivo.TryGetValue(nodo, ya) Then
                        objetivo(nodo) = (p.Reposo(k), p.Nombre)
                    ElseIf Not ya.Mundo.Equals(p.Reposo(k), 0) Then
                        avisos.AppendLine($"{p.Nombre}: the view draws bone '{nombre}' at a rest world other than {ya.Forma}'s, and the file holds one node per name - the node keeps {ya.Forma}'s")
                        nAvisos += 1
                    End If
                Next
            ElseIf p.GeometriaReposo.HasValue Then
                Dim mundo As New Transform_Class(p.GeometriaReposo.Value)
                If Not Transform_Class.GetGlobalTransform(p.Clon, destNif).Equals(mundo, 0) Then mundo.EscribirComoLocal(DirectCast(p.Clon, NiflySharp.Blocks.NiAVObject))
            Else
                avisos.AppendLine($"{p.Nombre}: the view places no rest world of its geometry - it stays where its file's chain puts it, not assembled as the view")
                nAvisos += 1
            End If
        Next
        If objetivo.Count = 0 Then Return
        ' Top-down from the root: a node is written after its parent, so the parent's world is already the final one.
        Dim raiz = destNif.GetRootNode()
        If raiz Is Nothing Then Return
        Dim vistos As New HashSet(Of NiflySharp.Blocks.NiNode)(ReferenceEqualityComparer.Instance)
        Dim cola As New Queue(Of NiflySharp.Blocks.NiNode)
        ' the engine's tree of the destination, the one seat of a downward walk (NifLinkLaw.EngineChildren); this walk writes transforms only
        Dim arbol = NifLinkLaw.Arbol(destNif)
        cola.Enqueue(raiz) : vistos.Add(raiz)
        While cola.Count > 0
            Dim n = cola.Dequeue()
            Dim o As (Mundo As Transform_Class, Forma As String) = Nothing
            If objetivo.TryGetValue(n, o) AndAlso Not Transform_Class.GetGlobalTransform(n, destNif).Equals(o.Mundo, 0) Then
                Dim padre = NifLinkLaw.EngineParentNode(destNif, n)
                Dim mundoPadre = If(padre Is Nothing, New Transform_Class(), Transform_Class.GetGlobalTransform(padre, destNif))
                mundoPadre.Inverse().ComposeTransforms(o.Mundo).EscribirComoLocal(n)
            End If
            For Each c In NifLinkLaw.EngineChildren(destNif, arbol, n)
                Dim h = TryCast(c, NiflySharp.Blocks.NiNode)
                If h IsNot Nothing AndAlso vistos.Add(h) Then cola.Enqueue(h)
            Next
        End While
        End Using
    End Sub

    ''' <summary>The shape to clone from: <paramref name="forma"/> itself when its NIF is of the destination's version; from a Skyrim LE NIF (stream 83)
    ''' into a Skyrim SE file, the same shape of a private copy of its NIF converted by the library (Nifcontent_Class_Manolo.Optimize, the conversion
    ''' the FaceGen bake calls; the live NIF is only read: Save_To_Bytes_Manolo without its normalizations), one conversion per NIF and form in
    ''' <paramref name="convertidos"/>. <paramref name="cabeza"/>: as the Creation Kit writes a head part, a BSDynamicTriShape; else a BSTriShape. The
    ''' conversion keeps every vertex and the triangles in the data's order (the view's, the one the hidden triangles are indexed by). Nothing for any
    ''' other mix of versions: no conversion is known (the shape is a failure by name).</summary>
    Private Shared Function FuenteParaElDestino(nif As Nifcontent_Class_Manolo, forma As INiShape, destVersion As NiVersion, cabeza As Boolean,
                                                convertidos As Dictionary(Of (Nif As Nifcontent_Class_Manolo, Cabeza As Boolean), Nifcontent_Class_Manolo)) As (Nif As Nifcontent_Class_Manolo, Forma As INiShape)?
        If SameNifVersion(nif.Header.Version, destVersion) Then Return (nif, forma)
        If Not (nif.Header.Version.IsSK() AndAlso destVersion.IsSSE()) Then Return Nothing
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode export-scene [export-as-seen]'s directed mutant: the export before (a Skyrim LE shape not written)
        If NpcGateMutant.Activo("export-le-skipped") Then Return Nothing
#End If
        Dim copia As Nifcontent_Class_Manolo = Nothing
        If Not convertidos.TryGetValue((nif, cabeza), copia) Then
            copia = New Nifcontent_Class_Manolo()
            copia.Load_Manolo(nif.Save_To_Bytes_Manolo(normalizar:=False))
            copia.Optimize(Config_App.Game_Enum.Skyrim, headPartsOnly:=cabeza)
            convertidos((nif, cabeza)) = copia
        End If
        ' by its place among the NIF's shapes: the conversion replaces each block in place (and may rename a repeated one)
        Dim lugar = nif.GetShapes().ToList().FindIndex(Function(s) s Is forma)
        Return (copia, copia.GetShapes().ElementAt(lugar))
    End Function

    ''' <summary>THE filter of what Export Model writes and MeasureBakedBounds measures (one, so the box offered describes what is written): a mesh
    ''' the view draws (RenderableMesh.SeDibuja, the draw gate of every pass: «Export Model = what the view shows», D-S5-21; rev-201: a shape the
    ''' view hides - its hidden-shapes law with the box off, RenderHide, what the game never draws - is not written, and is no failure) and has no problem of
    ''' its own with (RenderableMesh.HuecoDeLaVista, a failure with its name: S9, user decision D3, also in a wireframe or a debug view, which draw a piece the
    ''' game's own frame cannot), and, with <paramref name="incluirHelpers"/> off, not a helper or marker of its file (the export's own option). A geometry without
    ''' triangles - an emitter of particles, an empty shape of an effect - is drawn as nothing: not written, and no failure.</summary>
    Private Shared Function SeExporta(mesh As PreviewModel.RenderableMesh, incluirHelpers As Boolean) As Boolean
        If mesh Is Nothing OrElse mesh.MeshData Is Nothing OrElse mesh.MeshData.Shape Is Nothing Then Return False
        If Not mesh.SeDibuja OrElse mesh.HuecoDeLaVista() IsNot Nothing Then Return False
        If If(mesh.MeshData.Meshgeometry.Indices?.Length, 0) = 0 Then Return False
        Return incluirHelpers OrElse Not HelperShapeGate.IsHelperOrMarker(mesh.MeshData.Shape)
    End Function

    ''' <summary>OpenTK.Mathematics.Vector3 → System.Numerics.Vector3 (mismo nombre, structs distintos).</summary>
    Private Shared Function ToNumerics(v As Vector3) As System.Numerics.Vector3
        Return New System.Numerics.Vector3(v.X, v.Y, v.Z)
    End Function

    ''' <summary>
    ''' Recorta la porción <c>BSTriShape</c> de un bloque dinámico, SIN transcribir la lista de campos:
    ''' se serializa el bloque y se lee de vuelta en un <c>BSTriShape</c>, que consume exactamente los
    ''' campos de SU nivel y descarta lo que agregó la subclase. El recorte lo define el <c>Sync</c>
    ''' GENERADO, así que sigue siendo correcto cuando NiflySharp agregue un campo — a diferencia de
    ''' una copia campo por campo, que se pudre en silencio (es la forma exacta de los defectos que
    ''' este export ya se comió: UVs y pesos destruidos por un resize que nadie repuso).
    ''' <para>El <c>Sync</c> generado invoca <c>BeforeSync</c>/<c>AfterSync</c> por su cuenta, o sea que
    ''' el round-trip pasa por los mismos hooks que un guardado real. Refs y strings viajan como
    ''' ÍNDICES del header y el bloque ya vive en este mismo NIF, así que siguen siendo válidos.</para>
    ''' <para>Lo único que el índice NO trae es el TEXTO del string: el guardado rearma la tabla del
    ''' header desde los textos resueltos, así que sin copiarlos los shapes salen SIN NOMBRE (medido:
    ''' <c>Header.strings</c> 12 → 7). Se copian por posición sobre <c>INiObject.StringRefs</c>, que
    ''' también enumera el generador.</para>
    ''' <para>VERIFICADO con Tools\NifFullDiff sobre el FaceGeom vanilla 0001325c: 91.700 hojas
    ''' comparadas y las únicas diferencias son el tipo del bloque, el campo <c>DynamicVertexSize</c>
    ''' del descriptor (que en un shape no dinámico DEBE ser 0) y el bookkeeping del header. El
    ''' archivo pasa de 152.287 a 108.000 bytes: la geometría dejó de estar duplicada.</para>
    ''' </summary>
    Private Shared Function RecortarABSTriShape(nif As Nifcontent_Class_Manolo,
                                                dyn As NiflySharp.Blocks.BSDynamicTriShape) As NiflySharp.Blocks.BSTriShape
        Using ms As New IO.MemoryStream()
            Dim w As New NiflySharp.Stream.NiStreamWriter(ms, nif)
            dyn.Sync(New NiflySharp.Stream.NiStreamReversible(w))
            ms.Position = 0
            Dim r As New NiflySharp.Stream.NiStreamReader(ms, nif)
            Dim plano As New NiflySharp.Blocks.BSTriShape()
            plano.Sync(New NiflySharp.Stream.NiStreamReversible(r))

            Dim srcRefs = dyn.StringRefs.ToList()
            Dim dstRefs = plano.StringRefs.ToList()
            If srcRefs.Count <> dstRefs.Count Then Return Nothing   ' antes que guardar algo mutilado
            For i = 0 To srcRefs.Count - 1
                dstRefs(i).String = srcRefs(i).String
            Next
            Return plano
        End Using
    End Function



    ''' <summary>
    ''' Máscara de vértices que NO viajan al NIF, con los DOS mecanismos con que el render oculta
    ''' geometría:
    ''' <para>(1) VERTEX-ZAP: <c>ApplyZaps=True</c> + <c>VertexMask(i)=-1</c> (pelo). Se cae el vértice y
    ''' todo triángulo que lo toque — el predicado exacto de Render.vb. AGNOSTICO a qué partición se
    ''' zapeó (Top / Long / Both): keyea puro en <c>VertexMask(i)=-1</c>.</para>
    ''' <para>(2) OCLUSION POR SEGMENTO/PARTICION: el cuerpo/armor tapado por otra prenda. NO toca
    ''' <c>VertexMask</c> — el render la aplica FILTRANDO EL INDEX BUFFER en <c>EnsureZapIndexBuffer</c>
    ''' (Render.vb:2689+). Un vértice se cae si ningún triángulo VIVO lo referencia.</para>
    ''' <para>El set NO se recalcula acá: se le pregunta a la ley con que el render filtra lo que dibuja
    ''' (<c>mesh.HiddenTriangles</c>). Recalcularlo sería reproducir el criterio (toggle
    ''' DrawHiddenSegments + rama FO4-por-segmento / SSE-por-partición + máscaras), y dos copias del
    ''' criterio se desincronizan en cuanto alguien toque el render. Está indexado por índice de
    ''' triángulo del shape = el MISMO orden que <c>liveGeom.Indices</c>.</para>
    ''' <para>ESTÁ EXTRAÍDA A PROPÓSITO: la consumen el export (para compactar) Y
    ''' <see cref="MeasureBakedBounds"/> (para que el diálogo muestre el bbox que el export va a
    ''' producir). Con dos copias, el número que ve el usuario y el que se escribe divergen en cuanto
    ''' alguien toque una sola.</para>
    ''' </summary>
    ''' <param name="hasOcclusion">Sale True si algún triángulo está oculto por segmento/partición.</param>
    ''' <param name="allTrianglesHidden">Sale True si NO queda ningún triángulo vivo: el shape entero es
    ''' invisible y no se exporta (no es un fallo — en pantalla tampoco hay nada).</param>
    ''' <summary>rev-97 of the S5 closing (user decision D-S5-21 of 25-nov-2026: "Export Model" = what the view shows): THE one reading of
    ''' the triangles the export leaves out - the set the render draws the shape without (<c>mesh.HiddenTriangles</c>, the law that filters its
    ''' element buffer: SegmentLaw), so the export follows the box "Render hidden segments" as the view does, whatever the camera has in view.
    ''' CierreEnLoteNpcGate --mode export-scene [export-as-seen] judges it in both positions of the box, with two directed mutants (DEBUG
    ''' only, NpcGateMutant): "export-keeps-hidden" (the hidden set ignored: what the view hides exported) and "export-drops-shown" (the
    ''' game's worn and outside-segment masks applied whatever the box: what the view shows dropped).</summary>
    Private Shared Function TriangulosOcultosDibujados(mesh As PreviewModel.RenderableMesh, src As IRenderableShape) As Boolean()
        Dim occl As Boolean() = mesh.HiddenTriangles
#If DEBUG Then
        If NpcGateMutant.Activo("export-keeps-hidden") Then Return Nothing
        If NpcGateMutant.Activo("export-drops-shown") Then
            Dim subIdx = TryCast(src?.NifShape, NiflySharp.Blocks.BSSubIndexTriShape)
            If subIdx IsNot Nothing Then
                Dim puesta = BSTriShapeGeometry.ComputeHiddenTriangles(subIdx, src.CoveredSlotsMask, src.OccluderSlotMask, src.OccluderConDispositivo)
                Dim fuera = BSTriShapeGeometry.OutsideSegmentTriangles(subIdx)
                Dim n = CInt(subIdx.TriangleCount)
                Dim h(n - 1) As Boolean
                For i = 0 To n - 1
                    h(i) = (occl IsNot Nothing AndAlso i < occl.Length AndAlso occl(i)) OrElse (puesta IsNot Nothing AndAlso i < puesta.Length AndAlso puesta(i)) OrElse
                           (fuera IsNot Nothing AndAlso i < fuera.Length AndAlso fuera(i))
                Next
                Return h
            End If
        End If
#End If
        Return occl
    End Function

    Private Shared Function ComputeVertexDropMask(mesh As PreviewModel.RenderableMesh,
                                                  srcRenderable As IRenderableShape,
                                                  liveGeom As SkinnedGeometry,
                                                  n As Integer,
                                                  ByRef hasOcclusion As Boolean,
                                                  ByRef allTrianglesHidden As Boolean) As Boolean()
        Dim vm = liveGeom.VertexMask
        Dim hasZap As Boolean = srcRenderable.ApplyZaps AndAlso vm IsNot Nothing AndAlso vm.Length = n
        Dim occl As Boolean() = TriangulosOcultosDibujados(mesh, srcRenderable)
        hasOcclusion = occl IsNot Nothing AndAlso Array.IndexOf(occl, True) >= 0
        allTrianglesHidden = False

        ' El segundo término sólo corre con hasOcclusion, así que el camino sin oclusión queda
        ' idéntico byte a byte al de antes.
        Dim vertexDropped(n - 1) As Boolean
        For i = 0 To n - 1
            vertexDropped(i) = hasZap AndAlso vm(i) = -1.0F
        Next
        If Not hasOcclusion Then Return vertexDropped

        Dim idxAll = liveGeom.Indices
        Dim referenced(n - 1) As Boolean
        Dim liveTris As Integer = 0
        If idxAll IsNot Nothing Then
            Dim t2 = 0
            While t2 + 2 < idxAll.Length
                Dim ta = CInt(idxAll(t2)), tb = CInt(idxAll(t2 + 1)), tc = CInt(idxAll(t2 + 2))
                Dim triIdx = t2 \ 3
                Dim hidden = (triIdx < occl.Length AndAlso occl(triIdx))
                If Not hidden AndAlso ta >= 0 AndAlso ta < n AndAlso tb >= 0 AndAlso tb < n AndAlso tc >= 0 AndAlso tc < n Then
                    If Not vertexDropped(ta) AndAlso Not vertexDropped(tb) AndAlso Not vertexDropped(tc) Then
                        referenced(ta) = True : referenced(tb) = True : referenced(tc) = True
                        liveTris += 1
                    End If
                End If
                t2 += 3
            End While
        End If
        If liveTris = 0 Then
            allTrianglesHidden = True
            Return vertexDropped
        End If
        For i = 0 To n - 1
            If Not referenced(i) Then vertexDropped(i) = True
        Next
        Return vertexDropped
    End Function

    ''' <summary>Bounding box del modelo tal como lo dejaría un export UNSKINNED, en las coordenadas que
    ''' quedarían en el NIF destino, más el conteo de vértices que lo produjeron (0 = no hay nada que
    ''' medir).</summary>
    Public Structure BakedBounds
        Public Min As System.Numerics.Vector3
        Public Max As System.Numerics.Vector3
        Public VertexCount As Integer
        Public ReadOnly Property IsUsable As Boolean
            Get
                Return VertexCount > 0
            End Get
        End Property
        Public ReadOnly Property Height As Single
            Get
                Return If(VertexCount > 0, Max.Z - Min.Z, 0.0F)
            End Get
        End Property
        ''' <summary>Posición por defecto del locator del menú de carga: centrado en XY y a
        ''' <paramref name="heightFraction"/> del alto desde la base.</summary>
        Public Function ZoomTargetAt(heightFraction As Single) As System.Numerics.Vector3
            If VertexCount = 0 Then Return New System.Numerics.Vector3(0, 0, 0)
            Return New System.Numerics.Vector3((Min.X + Max.X) * 0.5F,
                                               (Min.Y + Max.Y) * 0.5F,
                                               Min.Z + (Max.Z - Min.Z) * heightFraction)
        End Function
    End Structure

    ''' <summary>
    ''' Mide el bbox que produciría un export unskinned de <paramref name="meshes"/>, SIN escribir nada.
    ''' Existe para que el diálogo pueda ofrecer un valor por defecto editable para el locator del menú
    ''' de carga y para que ese número sea EL MISMO que se escribiría.
    ''' <para>Aplica los mismos descartes que el export: shapes sin datos, <c>RenderHide</c>,
    ''' shapes enteramente ocluidos, y por vértice la máscara de
    ''' <see cref="ComputeVertexDropMask"/>. Las posiciones salen del MISMO transform world-pose
    ''' (<c>PerVertexSkinMatrix</c>) que usa el bake.</para>
    ''' <para>Un shape que el export falle DESPUÉS de esto (clone fallido, partición irremapeable) sí
    ''' cuenta acá y no allá. Es un residuo conocido y acotado: cuando pasa, el export ya le muestra al
    ''' usuario el cuadro de shapes fallidos.</para>
    ''' </summary>
    Public Shared Function MeasureBakedBounds(meshes As IEnumerable(Of PreviewModel.RenderableMesh),
                                              Optional incluirHelpers As Boolean = True) As BakedBounds
        Dim result As New BakedBounds With {
            .Min = New System.Numerics.Vector3(Single.MaxValue, Single.MaxValue, Single.MaxValue),
            .Max = New System.Numerics.Vector3(Single.MinValue, Single.MinValue, Single.MinValue),
            .VertexCount = 0
        }
        If meshes Is Nothing Then Return result

        For Each mesh In meshes
            If Not SeExporta(mesh, incluirHelpers) Then Continue For   ' the filter of Export: what is measured is what is written
            Dim srcRenderable = mesh.MeshData.Shape
            Try
                If mesh.MeshData.Meshgeometry.Vertices IsNot Nothing Then
                    SkinningHelper.GetWorldVertices(mesh.MeshData.Meshgeometry)
                End If
                Dim liveGeom = mesh.MeshData.Meshgeometry
                Dim localVerts = liveGeom.Vertices
                Dim perVtxMat = liveGeom.PerVertexSkinMatrix
                If localVerts Is Nothing OrElse perVtxMat Is Nothing OrElse localVerts.Length <> perVtxMat.Length Then Continue For
                Dim n = localVerts.Length

                Dim hasOccl As Boolean, allHidden As Boolean
                Dim dropped = ComputeVertexDropMask(mesh, srcRenderable, liveGeom, n, hasOccl, allHidden)
                If allHidden Then Continue For

                For i = 0 To n - 1
                    If dropped(i) Then Continue For
                    ' PerVertexSkinMatrix se guarda en Single; el exportador sigue haciendo su cuenta en Double.
                    ' Sin reconstruir la Matrix4 y ensancharla: ver SkinMatricesSoA.TransformarPosicion.
                    Dim wv = perVtxMat.TransformarPosicion(i, localVerts(i))
                    Dim p As New System.Numerics.Vector3(CSng(wv.X), CSng(wv.Y), CSng(wv.Z))
                    result.Min = System.Numerics.Vector3.Min(result.Min, p)
                    result.Max = System.Numerics.Vector3.Max(result.Max, p)
                    result.VertexCount += 1
                Next
            Catch
                ' Medir nunca puede voltear el diálogo: un shape degenerado simplemente no aporta.
            End Try
        Next
        Return result
    End Function

    ''' <summary>Nombre EXACTO del locator que el menú de carga de FO4 busca. Medido: aparece con esta
    ''' grafía en 63 de los 173 <c>Meshes\LoadScreenArt\*.nif</c> vanilla. No es configurable — lo lee el
    ''' motor por nombre.</summary>
    Private Const LoadScreenZoomTargetName As String = "LoadingMenuZoomTarget"

    ''' <summary>Altura del pivote como fracción del alto del modelo, medida desde su base.
    ''' <para>Vanilla NO usa ninguna fórmula: los 63 casos están puestos a mano y la fracción va de 0,218 a
    ''' 0,994 (mediana 0,769), con 6 archivos que directamente lo dejaron en (0,0,0). Pero el cluster de
    ''' bípedos erguidos —que es lo que este exporter produce— cae en 0,78..0,95, y 0,85 los reproduce
    ''' dentro de ±10 % (raider −3,5 %, super mutante −1,2 %, synths +1,9 %, protectron +2,6 %).</para>
    ''' <para>En un NPC NO erguido (cuadrúpedo, mirelurk, stingwing) el punto más alto es el lomo o las
    ''' alas y no la cabeza, y esta fracción se va hasta 51 % de error. No hay regla geométrica que lo
    ''' resuelva: dónde está la cabeza no está en el bounding box. Ese caso se corrige a mano sobre el NIF.</para></summary>
    Private Const LoadScreenZoomHeightFraction As Single = 0.85F

    ''' <summary>¿El destino es FO4? El locator del menú de carga es exclusivo de ese motor (0 de 139
    ''' loadscreens de SSE lo traen), así que se pregunta por la versión que REALMENTE se va a escribir y
    ''' no por el toggle del diálogo.</summary>
    Private Shared Function IsFallout4Target(v As NiVersion) As Boolean
        Return v IsNot Nothing AndAlso v.UserVersion = 12 AndAlso v.StreamVersion = 130
    End Function

    ''' <summary>
    ''' Cuelga el locator <c>LoadingMenuZoomTarget</c> de la raíz del NIF destino, en el centro XY del
    ''' modelo y a <see cref="LoadScreenZoomHeightFraction"/> de su alto.
    ''' <para>TIENE que ir DESPUÉS del <c>RemoveUnreferencedBlocks</c> del exporter, igual que el
    ''' reparent de <c>FaceGenBuilder</c>: así el índice que devuelve <c>AddBlock</c> es el final.</para>
    ''' <para>Y TIENE que quedar referenciado desde <c>root.Children</c>, no basta con
    ''' <c>AddBlock</c>. <c>NifFile.Save</c> corre con los defaults de <c>NifFileSaveOptions</c>
    ''' (<c>RemoveUnreferencedBlocks=True</c>, <c>SortBlocks=True</c>): un bloque suelto lo borra el
    ''' primero, y para el segundo <c>GetParentNode</c> daría Nothing y lo trataría como un SEGUNDO nodo
    ''' raíz. Con el ref puesto, <c>NiNode.Sync</c> recalcula <c>NumChildren</c> desde la lista y
    ''' <c>UpdateHeaderStrings</c> mete el nombre en la tabla del header — nada más que tocar.</para>
    ''' <para>La rotación se escribe identidad EXPLÍCITA: <c>Matrix33</c> arranca en ceros, y una matriz
    ''' nula no es una rotación válida. <c>Scale</c> ya viene 1.0 por default pero se fija igual.</para>
    ''' </summary>
    Private Shared Function AddLoadScreenZoomTarget(nif As Nifcontent_Class_Manolo,
                                                    placement As LoadScreenNodePlacement) As Boolean
        Dim root = nif.GetRootNode()
        If root Is Nothing OrElse root.Children Is Nothing Then Return False

        ' El cruce de ejes es REAL, no un descuido: Transform_Class.EulerXYZToMatrix33 toma
        ' (yaw=Z, pitch=Y, roll=X) en ese orden, mientras que el placement guarda grados POR EJE porque
        ' es como están etiquetados los campos del diálogo. Con rotación cero da la identidad exacta,
        ' que es lo que traen los 63 loadscreens vanilla.
        Dim rot = placement.RotationDegrees
        Dim m As NiflySharp.Structs.Matrix33 =
            If(rot.X = 0.0F AndAlso rot.Y = 0.0F AndAlso rot.Z = 0.0F,
               New NiflySharp.Structs.Matrix33 With {.M11 = 1.0F, .M22 = 1.0F, .M33 = 1.0F},
               Transform_Class.EulerXYZToMatrix33(rot.Z, rot.Y, rot.X))

        Dim node As New NiflySharp.Blocks.NiNode() With {
            .Name = New NiflySharp.NiStringRef(LoadScreenZoomTargetName),
            .Flags_ui = &HEUI,
            .Rotation = m,
            .Scale = placement.Scale,
            .Translation = placement.Position
        }
        root.Children.AddBlockRef(nif.AddBlock(node))
        Return True
    End Function

    ''' <summary>Versión del NIF destino según el juego activo, con el mismo criterio que el bake
    ''' de FaceGen (<c>FaceGenBuilder</c>: <c>Config_App.Current.Game = Skyrim</c> ⇒ SSE). Sin
    ''' <c>Config_App.Current</c> se mantiene el default histórico (FO4).</summary>
    Private Shared Function TargetVersionForCurrentGame() As NiVersion
        If Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then
            Return NiVersion.GetSSE()   ' 20.2.0.7, user 12, stream 100
        End If
        Return NiVersion.GetFO4()       ' 20.2.0.7, user 12, stream 130
    End Function

    ''' <summary>Dos NIF se serializan con las mismas leyes sólo si coinciden file/user/stream.
    ''' El stream es el que separa FO4 (130) de SSE (100) y de Oldrim (83) dentro del mismo
    ''' file version 20.2.0.7, así que comparar sólo el file version no alcanza.</summary>
    Private Shared Function SameNifVersion(a As NiVersion, b As NiVersion) As Boolean
        If a Is Nothing OrElse b Is Nothing Then Return True   ' sin dato, no bloquear el export
        Return a.FileVersion = b.FileVersion AndAlso
               a.UserVersion = b.UserVersion AndAlso
               a.StreamVersion = b.StreamVersion
    End Function

    ''' <summary>Etiqueta legible de una versión para los mensajes de fallo de la UI.</summary>
    Private Shared Function DescribeVersion(v As NiVersion) As String
        If v Is Nothing Then Return "unknown"
        Dim game As String
        If v.UserVersion = 12 AndAlso v.StreamVersion = 130 Then
            game = "Fallout 4"
        ElseIf v.UserVersion = 12 AndAlso v.StreamVersion = 100 Then
            game = "Skyrim SE"
        ElseIf v.UserVersion = 12 AndAlso v.StreamVersion = 83 Then
            game = "Skyrim LE"
        Else
            game = "unsupported"
        End If
        Return $"{game} (user {v.UserVersion}, stream {v.StreamVersion})"
    End Function

    ''' <summary>Build a game-matching NIF from the live rendered meshes and write it to
    ''' <paramref name="outPath"/>. Bakes each visible shape's world-pose vertices/normals/
    ''' tangents/bitangents through its per-vertex skin matrices, applies hair-zap vertex
    ''' compaction, strips skin on the clones, drops orphaned skin blocks and saves.
    ''' Never throws — failures surface via <see cref="ExportResult"/>.</summary>
    ''' <summary>Export Model unskinned (user decision 23-dec-2026, «Huesos trabados»): <paramref name="mesh"/> keeps its skin, its bones locked at the exported frame.
    ''' Skyrim SE's skin is lit by a model-space normal map, drawn for the bind pose: the game turns it with the bones, and without a skin only with the whole
    ''' shape - a raised arm came out almost black -, and its programs without SKINNED do not normalize the map's normal, which takes the shine off at rest too
    ''' (0x05006605 against 0x05006607). The game's own loading screens do the same (loadscreenmalenord.nif and 6 more of 13 keep the skin). A shape without a
    ''' skin of its file, or of Fallout 4 (0 of 964 exported shapes have such normals), is baked as before.</summary>
    Private Shared Function EsDeHuesosTrabados(mesh As PreviewModel.RenderableMesh, destino As NiVersion) As Boolean
        If IsFallout4Target(destino) Then Return False
        Dim s = mesh.MeshData.Shape
        If Not s.IsSkinned OrElse If(TryCast(s, IRuntimeSkinOverride)?.HasSyntheticSkin, False) Then Return False
        Dim m = mesh.MeshData.Material?.MaterialBase
        Return m IsNot Nothing AndAlso Not m.IsBGEM() AndAlso m.ModelSpaceNormals
    End Function

    ''' <summary>The bones of the unskinned export's skinned shapes, made the file's own: every node under the root takes a name no skeleton has
    ''' (<see cref="NombreDeHuesoTrabado"/>), so an application that places bones by name (Wardrobe Manager with the user's skeleton) takes them from the file and
    ''' the skin stays with the clothes; and each skin becomes a NiSkinInstance, without body parts, as in the game's loading screens: nothing of it is worn, and
    ''' the triangles a body part hid were left out already.</summary>
    Private Shared Sub TrabarLosHuesos(destNif As Nifcontent_Class_Manolo, piezas As List(Of PiezaExportada))
        For Each p In piezas
            Dim d = destNif.GetBlock(Of NiflySharp.Blocks.BSDismemberSkinInstance)(p.Clon.SkinInstanceRef)
            If d IsNot Nothing Then destNif.ReplaceBlock(d, New NiflySharp.Blocks.NiSkinInstance With {.Data = d.Data, .SkinPartition = d.SkinPartition, .SkeletonRoot = d.SkeletonRoot, .NumBones = d.NumBones, .Bones = d.Bones})
        Next
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode export-scene --export-mode unskinned [export-locked-bones]'s directed mutant: the skeleton's names kept
        If NpcGateMutant.Activo("export-locked-names-kept") Then Return
#End If
        Dim etiqueta = Convert.ToHexString(Security.Cryptography.SHA256.HashData(destNif.Save_To_Bytes_Manolo())).Substring(0, 8)
        Dim raiz = destNif.GetRootNode()
        For Each nodo In destNif.Blocks.OfType(Of NiflySharp.Blocks.NiNode)()
            If nodo IsNot raiz AndAlso Not String.IsNullOrEmpty(nodo.Name?.String) Then nodo.Name.String = NombreDeHuesoTrabado(nodo.Name.String, etiqueta)
        Next
    End Sub

    ''' <summary>THE name of a locked bone: the bone's own, « #export-» and the file's tag (the start of its content's hash: two exports in one scene do not share
    ''' a bone unless they are the same export).</summary>
    Friend Shared Function NombreDeHuesoTrabado(hueso As String, etiqueta As String) As String
        Return $"{hueso} #export-{etiqueta}"
    End Function

    ''' <summary>The written shape <paramref name="forma"/> gets a pass the game draws, asked with the view's own predicate on the shape as the file will hold it
    ''' (RenderableMesh.PaseDeUnaForma): dropping the skin changes the technique, and the game's shader cache does not hold every technique without SKINNED.
    ''' The change that gives it a program of the game (RenderableMesh.CambioQueDaPrograma) is written: vertex colours, white and with the property's flag (bit 5
    ''' of the second flags in both games), which multiply - measured on 5 NPC with the same camera, 0 pixels -; or Skyrim SE's hair decal without
    ''' ZBuffer_Write, the change that moves its image least (15 NPC, same camera; the other one, without the decal bits, in 1 of 15): the game's shadow map then
    ''' leaves that piece out (a decal is registered there only with ZBuffer_Write, 0x14151EC24..C7D). Nothing when it has its pass; else why not: a shape the file would hold and the game would not
    ''' draw is a failure with its name, not a silent hole.</summary>
    Private Shared Function DarPaseDelJuego(destNif As Nifcontent_Class_Manolo, forma As INiShape, vista As PreviewModel.RenderableMesh) As String
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode export-scene [export-has-pass]'s directed mutant: the export before 22-dec-2026
        If NpcGateMutant.Activo("export-no-pass-check") Then Return Nothing
#End If
        Dim tri = TryCast(forma, NiflySharp.Blocks.BSTriShape)
        ' the vertex descriptor as the save writes it (FinalizeData computes it there): the laws read its offsets
        Dim preguntar = Function()
                            tri?.CalcDataSizes(destNif.Header.Version)
                            Return vista.PaseDeUnaForma(New NifRenderableShape(destNif, forma, 0))
                        End Function
        Dim pase = preguntar()
        If pase.Motivo Is Nothing Then Return Nothing
        Dim shader = destNif.GetShader(forma)
        Select Case pase.Cambio
            Case PreviewModel.RenderableMesh.CambioDePrograma.ColoresDeVertice
                If tri Is Nothing Then Return pase.Motivo
                ' the flag is off, so the view drew none of the colours the vertices may carry: white over them too
                tri.SetVertexColors(Enumerable.Repeat(New NiflySharp.Structs.Color4(1.0F, 1.0F, 1.0F, 1.0F), tri.VertexCount).ToList())
                shader.HasVertexColors = True
            Case PreviewModel.RenderableMesh.CambioDePrograma.SinEscrituraDeProfundidad
                NiflySharp.Helpers.ShaderHelper.SetFlagSF2(shader, CUInt(NiflySharp.Enums.SkyrimShaderPropertyFlags2.ZBuffer_Write), False)
            Case Else
                Return pase.Motivo
        End Select
        Return preguntar().Motivo
    End Function

    ''' <summary>Export Model: the meshes the view draws to one NIF at <paramref name="outPath"/>. Skinned (<see cref="SceneExportOptions.Skinned"/>):
    ''' each shape in its bind space with its skin, the bone nodes assembled as the view at rest (<see cref="ArmarComoLaVista"/>); unskinned: each
    ''' vertex baked by the view's own skin matrix of the frame drawn (the world cache), no skin. <paramref name="esqueletos"/>: the view's resolver
    ''' of each shape's skeleton (PreviewControl.Intent.SkeletonResolver; Nothing = the default skeleton, as the view's passes).</summary>
    Public Shared Function Export(meshes As IEnumerable(Of PreviewModel.RenderableMesh), outPath As String,
                                  Optional options As SceneExportOptions = Nothing,
                                  Optional facePlan As FaceTexturePlan = Nothing,
                                  Optional esqueletos As ISkeletonResolver = Nothing) As ExportResult
        NifStaticState.FilesMayHaveChanged()
        ' Sin opciones = el comportamiento histórico de esta función: unskinned, sin tocar texturas.
        Dim opts = If(options, New SceneExportOptions() With {.Skinned = False, .RepointFaceTextures = False})
        ' La versión del NIF destino es GAME-AWARE. Estuvo clavada en NiVersion.GetFO4()
        ' (stream 130) y en modo Skyrim eso NO era sólo un header equivocado: los shapes SSE
        ' (stream 100) clonados a un destino stream 130 se serializan con las leyes de FO4 y el
        ' vertex data NO se emite. MEDIDO con Tools\SceneNifExportVersionProbe sobre los fixtures
        ' de nifly (TestNifFile_Skinned_SE / _FO4), clonando + strip skin + Save_As_Manolo:
        ' src SSE → dest FO4 : 1.965 bytes, reload verts=0 tris=68 malla vacía
        ' src SSE → dest SSE : 9.515 bytes, reload verts=136 tris=68
        ' src FO4 → dest FO4 : 7.671 bytes, reload verts=136 tris=68 (control)
        ' src FO4 → dest SSE : 2.093 bytes, reload verts=0 tris=68 el daño en espejo
        ' El daño es simétrico ⇒ la causa es el MISMATCH de versión, no el juego en sí. De ahí
        ' también la guarda por shape de más abajo.
        Dim destVersion As NiVersion = TargetVersionForCurrentGame()
        Dim destNif As New Nifcontent_Class_Manolo()
        destNif.Create(destVersion, withRootNode:=True)

        Dim shapesWritten As Integer = 0
        Dim shapesFailed As Integer = 0
        Dim failureDetails As New System.Text.StringBuilder()
        Dim skinToneWritten As Integer = 0
        Dim skinToneSkipped As Integer = 0
        Dim skinToneSkippedDetails As New System.Text.StringBuilder()
        Dim destIdx As Integer = 0
        ' Export Model assembled (Skinned): each written clone with the rest worlds the view drew it with (ArmarComoLaVista, after the loop).
        Dim armado As New List(Of PiezaExportada)
        Dim armadoAvisos As New System.Text.StringBuilder(), nArmadoAvisos As Integer = 0
        Dim escalaHorneada As New System.Text.StringBuilder(), nEscalaHorneada As Integer = 0
        Dim caraSinHornear As String = Nothing, caraEditada As String = Nothing
        Dim convertidos As New Dictionary(Of (Nif As Nifcontent_Class_Manolo, Cabeza As Boolean), Nifcontent_Class_Manolo)   ' FuenteParaElDestino
        ' The names already written (NombreUnicoDeExport) and each written mesh with its name (ExportResult.Escritas).
        Dim nombresEscritos As New HashSet(Of String)(ComparadorDeNombres)
        Dim escritas As New List(Of (Malla As PreviewModel.RenderableMesh, Nombre As String))

        For Each mesh In meshes
            If Not SeExporta(mesh, opts.IncludeHelperShapes) Then
                ' N3 of 23-dec-2026: a shape the game draws and the preview cannot is not in the file either: a failure with its name, not a silent omission
                Dim hueco = mesh?.HuecoDeLaVista()
                If hueco IsNot Nothing AndAlso (opts.IncludeHelperShapes OrElse Not HelperShapeGate.IsHelperOrMarker(mesh.MeshData.Shape)) Then
                    shapesFailed += 1
                    failureDetails.AppendLine($"{If(mesh.MeshData.Shape.NifShape?.Name?.String, "(unnamed)")}: the view cannot draw it, so it was not exported: {hueco}")
                End If
                Continue For
            End If
            Dim srcRenderable = mesh.MeshData.Shape
            Dim srcINiShape = srcRenderable.NifShape
            Dim srcNif = srcRenderable.NifContent
            If srcINiShape Is Nothing OrElse srcNif Is Nothing Then Continue For

            Dim shapeName = NombreUnicoDeExport(If(srcINiShape.Name?.String, $"Shape_{destIdx}"), nombresEscritos)

            ' Guarda de versión POR SHAPE. El destino ya se creó con la versión del juego activo,
            ' pero una escena puede traer un NIF de otra versión (típico en SSE: un mesh Oldrim
            ' stream 83 dentro de una instalación SE). Clonarlo igual produce el mismo vaciado de
            ' vertex data que la medición de arriba exhibe, y en SILENCIO: el NIF se escribe, el
            ' resumen dice "Wrote N shapes" y la malla sale sin vértices. Se falla explícito.
            ' Unskinned, Skyrim SE: a shape with model-space normals keeps its skin with the bones locked at the frame (EsDeHuesosTrabados); every other one drops it.
            Dim trabada = Not opts.Skinned AndAlso EsDeHuesosTrabados(mesh, destVersion)
            Dim conHuesos = opts.Skinned OrElse trabada
            Dim fuente As (Nif As Nifcontent_Class_Manolo, Forma As INiShape)? = Nothing
            Try
                fuente = FuenteParaElDestino(srcNif, srcINiShape, destVersion, conHuesos AndAlso srcRenderable.GameAttach = GameAttachKind.HeadPart, convertidos)
            Catch ex As Exception
                shapesFailed += 1
                failureDetails.AppendLine($"{shapeName}: its {DescribeVersion(srcNif.Header.Version)} NIF could not be converted to {DescribeVersion(destVersion)}: {ex.Message}")
                Continue For
            End Try
            Dim convertida = fuente.HasValue AndAlso fuente.Value.Nif IsNot srcNif
            If Not fuente.HasValue Then
                shapesFailed += 1
                failureDetails.AppendLine($"{shapeName}: source NIF is {DescribeVersion(srcNif.Header.Version)} but the export target is {DescribeVersion(destVersion)} — cross-version export would drop the vertex data, shape skipped")
                Continue For
            End If

            Try
                ' Guarantee PerVertexSkinMatrix is current before the bake reads it. After a GPU-mode
                ' animation play, RecomputeGPUBoneMatrices skips pass-2 (updatePerVertexSkin=False) and
                ' leaves PerVertexMatrixValid=False with PerVertexSkinMatrix STALE (SkinningHelper.vb
                ' ~889-908, 1099-1106). This Save dialog runs OFF the render loop with NO GL context, so
                ' nothing has recomputed it. GetWorldVertices is the SAME canonical CPU-only path the
                ' renderer's own world-cache readers use (Render.vb:1124/2562/3246, LayerMesh.De):
                ' it calls ComputeWorldSpaceCache → EnsurePerVertexSkinMatrix, which lazily re-blends
                ' PerVertexSkinMatrix from BoneMatsPose (pure Matrix4d math, GL-free) and sets
                ' PerVertexMatrixValid=True. Pass the LIVE field ByRef so the in-place element rewrite +
                ' the validity flag land on the live SkinnedGeometry — idempotent and identical to the
                ' renderer's next reader, so the on-screen model is not corrupted (it only fills the
                ' world cache + flips WorldCacheValid/PerVertexMatrixValid True; no dirty flag the
                ' renderer needs is cleared). When already valid this is a cheap no-op.
                ' Guard on Vertices IsNot Nothing exactly as the renderer's readers do
                ' — a degenerate geom falls through to the existing
                ' missing-data check below, which fails the shape gracefully.
                If mesh.MeshData.Meshgeometry.Vertices IsNot Nothing Then
                    SkinningHelper.GetWorldVertices(mesh.MeshData.Meshgeometry)
                End If

                ' Copy AFTER ensuring freshness. SkinnedGeometry is a STRUCT (Render.vb:1656), so this is
                ' a by-value snapshot — but PerVertexSkinMatrix is an array reference shared with the live
                ' field, and EnsurePerVertexSkinMatrix rewrote that array's elements in place above, so the
                ' bake below reads the now-fresh matrices through this copy.
                Dim liveGeom = mesh.MeshData.Meshgeometry
                Dim localVerts = liveGeom.Vertices  ' post-morph, pre-skin (shape-local).
                Dim perVtxMat = liveGeom.PerVertexSkinMatrix
                If localVerts Is Nothing OrElse perVtxMat Is Nothing OrElse localVerts.Length <> perVtxMat.Length Then
                    shapesFailed += 1
                    failureDetails.AppendLine($"{shapeName}: missing skin matrix / vertex data")
                    Continue For
                End If
                Dim n = localVerts.Length

                ' ── Compaction map: los DOS mecanismos con que el render oculta geometría ──
                ' (1) VERTEX-ZAP: ApplyZaps=True + VertexMask(i)=-1 (pelo). Se cae el vértice y todo
                '     triángulo que lo toque — el predicado exacto de Render.vb. AGNOSTICO a qué
                '     partición se zapeó (Top / Long / Both): keyea puro en VertexMask(i)=-1.
                ' (2) OCLUSION POR SEGMENTO/PARTICION: el cuerpo/armor tapado por otra prenda. NO toca
                '     VertexMask — el render la aplica FILTRANDO EL INDEX BUFFER en
                '     EnsureZapIndexBuffer (Render.vb:2689+). Este export miraba SOLO (1), así que los
                '     triángulos ocluidos —invisibles en pantalla— salían igual en el NIF.
                ' El set NO se recalcula acá: se le pregunta a la ley con que el render filtra lo que dibuja
                ' (mesh.HiddenTriangles). Rehacer el criterio acá (toggle DrawHiddenSegments + rama
                ' FO4-por-segmento / SSE-por-partición + máscaras) serían dos copias que se desincronizan en
                ' cuanto alguien toque el render. Está indexado por índice de triángulo del shape = el MISMO
                ' orden que liveGeom.Indices, la alineación en la que ya se apoya el provenance de más abajo.
                Dim hasOccl As Boolean
                Dim allHidden As Boolean
                Dim vertexDropped = ComputeVertexDropMask(mesh, srcRenderable, liveGeom, n, hasOccl, allHidden)
                Dim occl As Boolean() = TriangulosOcultosDibujados(mesh, srcRenderable)
                ' Shape enteramente oculto (el caso típico del body tapado en SSE, donde la
                ' oclusión por partición es whole-mesh): no se exporta, igual que un RenderHide.
                ' No cuenta como fallo — en pantalla tampoco hay nada.
                If allHidden Then
                    Logger.LogLazy(Function() $"[SCENE-EXPORT] '{shapeName}' SKIPPED: todos los triángulos ocluidos por segmento/partición")
                    Continue For
                End If

                ' oldToNew(i) mapea un vértice fuente sobreviviente a su índice compactado; -1 = removido.
                Dim oldToNew(n - 1) As Integer
                Dim nSurv As Integer = 0
                For i = 0 To n - 1
                    If vertexDropped(i) Then
                        oldToNew(i) = -1
                    Else
                        oldToNew(i) = nSurv
                        nSurv += 1
                    End If
                Next
                Dim zappedCount As Integer = n - nSurv
                ' Hay que reescribir la topología si se cayó algún vértice o si algún triángulo está
                ' oculto (puede haber oclusión sin pérdida de vértices si los comparte con un
                ' triángulo visible).
                Dim needsCompaction As Boolean = (zappedCount > 0) OrElse hasOccl

                ' Compute world-pose attributes per SURVIVING vertex (packed in oldToNew order). Position
                ' via TransformPosition; normals/tangents/bitangents via per-vertex normal matrix
                ' (transpose of inverse of upper-left 3x3 of the skin matrix). Same law the renderer uses (SkinningHelper.BakearVertice / FastSkin).
                ' Skinned: the rest worlds the view places the shape with, with the NPC's bone deformations (rev-202: the Morph layer, no
                ' Pose) - the file's bone nodes are set to them (ArmarComoLaVista) - and Fallout 4's per-bone scale array baked into the
                ' vertices (user decision 22-dec-2026: SkinningHelper.CorreccionDelArreglo, X per vertex; Nothing = nothing to correct).
                Dim reposo As (Huesos As Transform_Class(), Geometria As Matrix4d?)? = Nothing
                Dim correccion As Matrix4d() = Nothing
                If conHuesos Then
                    Dim capas = If(trabada, CapasDelHueso.Vista, CapasDelHueso.SinPose)
#If DEBUG Then
                    ' CierreEnLoteNpcGate --mode export-scene [export-rest-world]'s directed mutant: the rest without the Morph layer (amb9's)
                    If NpcGateMutant.Activo("export-rest-without-morph") Then capas = CapasDelHueso.Montaje
                    ' CierreEnLoteNpcGate --mode bones --exportar: the file's nodes at the frame's pose, the reference the unskinned export of that frame is
                    ' looked at against
                    If NpcGateMutant.Activo("export-with-pose") Then capas = CapasDelHueso.Vista
#End If
                    reposo = SkinningHelper.MundosDeReposo(srcRenderable, liveGeom, esqueletos?.ResolveFor(srcRenderable), capas)
                    Dim hornearArreglo = reposo.HasValue
#If DEBUG Then
                    ' [export-rest-world]'s directed mutant: the scale array not baked (the export before 22-dec-2026)
                    If NpcGateMutant.Activo("export-scale-array-ignored") Then hornearArreglo = False
#End If
                    If hornearArreglo Then correccion = SkinningHelper.CorreccionDelArreglo(srcRenderable, liveGeom, reposo.Value.Huesos)
                End If

                Dim worldPos As New List(Of System.Numerics.Vector3)(nSurv)
                Dim hasN = liveGeom.Normals IsNot Nothing AndAlso liveGeom.Normals.Length = n
                Dim hasT = liveGeom.Tangents IsNot Nothing AndAlso liveGeom.Tangents.Length = n
                Dim hasB = liveGeom.Bitangents IsNot Nothing AndAlso liveGeom.Bitangents.Length = n
                Dim worldN As List(Of System.Numerics.Vector3) = If(hasN, New List(Of System.Numerics.Vector3)(nSurv), Nothing)
                Dim worldT As List(Of System.Numerics.Vector3) = If(hasT, New List(Of System.Numerics.Vector3)(nSurv), Nothing)
                Dim worldB As List(Of System.Numerics.Vector3) = If(hasB, New List(Of System.Numerics.Vector3)(nSurv), Nothing)

                ' The frame the view draws: a converted shape's is the game's converter's (MarcoQueLeeElVs), any other's its file's.
                Dim nrmV = If(hasN, SkinningHelper.MarcoQueLeeElVs(srcRenderable.Geometry, liveGeom.Normals), Nothing)
                Dim tanV = If(hasT, SkinningHelper.MarcoQueLeeElVs(srcRenderable.Geometry, liveGeom.Tangents), Nothing)
                Dim bitV = If(hasB, SkinningHelper.MarcoQueLeeElVs(srcRenderable.Geometry, liveGeom.Bitangents, xEnFloat:=True), Nothing)
#If DEBUG Then
                ' [export-normals]'s directed mutant: the raw floats of a converted shape (the writer rounds where the game truncates)
                If NpcGateMutant.Activo("export-le-raw-normals") Then nrmV = liveGeom.Normals
#End If

                For i = 0 To n - 1
                    If oldToNew(i) < 0 Then Continue For  ' zapped crown vertex — drop from export

                    ' SKINNED: el vértice va en su espacio de BIND (post-morph, pre-skin), tal como
                    ' viene del NIF fuente. Es lo que hace el bake de FaceGen, cuyos archivos andan:
                    ' cada shape conserva el espacio en que fue autorado y su propio skinToBone.
                    If conHuesos AndAlso correccion Is Nothing Then
                        Dim lv = localVerts(i)
                        worldPos.Add(New System.Numerics.Vector3(CSng(lv.X), CSng(lv.Y), CSng(lv.Z)))
                        If hasN Then worldN.Add(ToNumerics(nrmV(i)))
                        If hasT Then worldT.Add(ToNumerics(tanV(i)))
                        If hasB Then worldB.Add(ToNumerics(bitV(i)))
                        Continue For
                    End If

                    ' Unskinned: the view's skin matrix of the vertex (PerVertexSkinMatrix, stored in Single, widened; the count goes on in
                    ' Double, read straight from the sections). Skinned with the scale array: the vertex's correction X (bind space to bind
                    ' space). Either way the same position, normal and tangent law below.
                    Dim m4 = If(conHuesos, correccion(i), perVtxMat.ComoMatrix4d(i))
#If DEBUG Then
                    ' CierreEnLoteNpcGate --mode export-scene --export-mode unskinned [export-rest-world]'s directed mutant: the vertex not baked
                    If Not conHuesos AndAlso NpcGateMutant.Activo("export-unskinned-bind") Then m4 = Matrix4d.Identity
#End If
                    Dim wv = Vector3d.TransformPosition(localVerts(i), m4)
                    worldPos.Add(New System.Numerics.Vector3(CSng(wv.X), CSng(wv.Y), CSng(wv.Z)))

                    If hasN OrElse hasT OrElse hasB Then
                        Dim nm As Matrix3d = SkinningHelper.NormalMatrixOrIdentity(m4)
                        Dim nm4 As Matrix4d = Matrix4d.Identity
                        nm4.M11 = nm.M11 : nm4.M12 = nm.M12 : nm4.M13 = nm.M13
                        nm4.M21 = nm.M21 : nm4.M22 = nm.M22 : nm4.M23 = nm.M23
                        nm4.M31 = nm.M31 : nm4.M32 = nm.M32 : nm4.M33 = nm.M33
                        ' liveGeom.Normals/Tangents/Bitangents estan en Single; el transform sigue en
                        ' Double (ADbl es exacta) y recien se redondea al armar el Vector3 de salida.
                        If hasN Then
                            ' `nm4` YA es la matriz de normales (Create_Normal_Matrix). TransformNormal la
                            ' invertia otra vez por dentro y la normal terminaba transformada por la matriz
                            ' CRUDA. Ver SkinningHelper.PorMatriz3x3 para la medicion (36,44 grados con shear).
                            Dim nrm = Vector3d.Normalize(SkinningHelper.PorMatriz3x3(RecalcTBN.ADbl(nrmV(i)), nm4))
                            worldN.Add(New System.Numerics.Vector3(CSng(nrm.X), CSng(nrm.Y), CSng(nrm.Z)))
                        End If
                        If hasT Then
                            ' T y B son direcciones SOBRE la superficie: van con la matriz cruda, no con la
                            ' de normales. `m4` es la matriz de skin de este vertice.
                            Dim tan = Vector3d.Normalize(SkinningHelper.PorMatriz3x3(RecalcTBN.ADbl(tanV(i)), m4))
                            worldT.Add(New System.Numerics.Vector3(CSng(tan.X), CSng(tan.Y), CSng(tan.Z)))
                        End If
                        If hasB Then
                            Dim bit = Vector3d.Normalize(SkinningHelper.PorMatriz3x3(RecalcTBN.ADbl(bitV(i)), m4))
                            worldB.Add(New System.Numerics.Vector3(CSng(bit.X), CSng(bit.Y), CSng(bit.Z)))
                        End If
                    End If
                Next

                Dim clonedINiShape = destNif.CloneShape_Original(fuente.Value.Forma, shapeName, fuente.Value.Nif)
                If clonedINiShape Is Nothing Then
                    shapesFailed += 1
                    failureDetails.AppendLine($"Clone failed: {shapeName}")
                    Continue For
                End If

                ' Reset clone's local T/R/S to identity. CloneShape_Original's unskinned branch
                ' (NifContent_Class.vb:407+) bakes srcShape's parent_chain (without root) into
                ' destShape.T/R/S so unskinned clones display at the right NIF-world position.
                ' Our verts are ALREADY in world coords (via PerVertexSkinMatrix, which absorbs
                ' parent_chain for unskinned and bone palette for skinned). Leaving the baked
                ' T/R/S in place would double-transform the verts.
                ' Sólo en unskinned, donde los vértices SÍ quedan en world y un T/R/S residual se
                ' sumaría encima. En skinned el vértice está en su espacio de bind y el T/R/S del
                ' shape es parte de cómo el NIF fuente lo coloca: tocarlo lo desplaza.
                If Not conHuesos Then
                    clonedINiShape.Translation = New System.Numerics.Vector3(0, 0, 0)
                    clonedINiShape.Rotation = New NiflySharp.Structs.Matrix33()
                    clonedINiShape.Scale = 1.0F
                End If

                ' Unskinned: the world positions in full precision, the form of an unskinned shape of Fallout 4 (EngineVertexPrecision.
                ' SubirAPrecisionCompleta) - before any write, so the positions and bitangents below land in the float fields.
                If Not conHuesos Then EngineVertexPrecision.SubirAPrecisionCompleta(destNif, clonedINiShape)

                ' Write world-pose attributes into the clone via its polymorphic adapter.
                Dim cloneRenderable As New NifRenderableShape(destNif, clonedINiShape, destIdx)
                Dim cloneAdapter = cloneRenderable.Geometry

                ' ResizeVertices NO conserva nada: reemplaza la lista empaquetada por BSVertexData
                ' NUEVOS en cero (BSTriShapeGeometry.vb:330-338), y este export sólo reescribe
                ' posiciones/normales/tangentes/bitangentes. MEDIDO con Tools\SceneNifExportVersionProbe
                ' sobre los fixtures de nifly, resize a n-1 + SetVertexPositions, en los DOS juegos:
                '   uv[0] (1,0000, 0,5000) → (0,0000, 0,0000) · "UVs todos en cero = True"
                '   skin weights suma 136,00 → 0,00
                ' Es decir: todo shape compactado salía con las UVs destruidas y la textura sin mapear.
                ' Por eso los atributos por-vértice que el resize se lleva puesto se snapshotean ANTES
                ' y se reescriben compactados por el mismo oldToNew. (Los pesos de skin no se reponen
                ' a propósito: este export es unskinned y más abajo tira el skin entero.)
                ' Snapshot de TODOS los atributos por vértice, por el camino de la librería.
                ' ANTES de cualquier escritura: ResizeVertices (que ApplyShapeGeometry llama
                ' adentro) reemplaza el vertex data por structs en CERO, así que todo campo que no
                ' se reescriba queda destruido — medido: UVs (1,0000, 0,5000) → (0,0000, 0,0000) y
                ' pesos de suma 136,00 → 0,00.
                Dim arrays = SkinningHelper.SnapshotSeparateArrays(cloneAdapter)
                ' A converted shape's weights: the ones the game's converter packs (0x14101BD20), which the view blends with - not the library's rounding.
                If convertida AndAlso arrays.Skinning.HasValue Then arrays.Skinning = SkinningHelper.PielQueDibujaElJuego(srcRenderable.Geometry)

                ' LA ESCRITURA NO SE HACE ACÁ. Este export tenía su propio camino a mano (setters
                ' sueltos + SetTriangles) en vez del canónico de la librería, y esa copia paralela ya
                ' se comió tres defectos: UVs destruidas, pesos destruidos y la partición de skin
                ' desincronizada. Ahora se arma el paquete completo y se publica de una sola vez con
                ' SkinningHelper.ApplyShapeGeometry — el MISMO punto que usan WM (split/merge) e
                ' InjectToTrishape, que sabe que ResizeVertices deja todo en cero y reescribe TODOS
                ' los campos por vértice + los triángulos con su provenance.
                Dim newTris As List(Of NiflySharp.Structs.Triangle) = Nothing
                Dim provenance As List(Of Integer) = Nothing

                ' Remap triangles after vertex compaction. Drop any triangle que toque un vértice
                ' caído (zap) O que esté oculto por segmento/partición; reindex the survivors through
                ' oldToNew; track per-new-triangle provenance (source triangle index) so
                ' SetTriangles(provenance) redistributes the BSSubIndexTriShape Segments/SubSegmentDatas
                ' consistently (the same contract WM's RemoveZaps uses → MorphingHelper.vb:226).
                ' liveGeom.Indices is in source-triangle order (SkinningHelper.vb:412 flattens
                ' GetTriangles()), so tr = oldTriIdx — la misma indexación que usa occl.
                Dim triCheckOk As Boolean = True
                If needsCompaction Then
                    Dim idxArr = liveGeom.Indices
                    If idxArr Is Nothing Then
                        triCheckOk = False
                    ElseIf nSurv > MaxUShortIndexableVerts Then
                        ' NiflySharp.Structs.Triangle almacena V1/V2/V3 como UShort, así que sólo puede
                        ' direccionar índices 0..65535 (⇒ como mucho 65536 vértices). Con nSurv por encima
                        ' de eso, el CUShort(na/nb/nc) de abajo TRUNCA en silencio (wraparound) y produce
                        ' una malla destrozada. No hay camino de índices de 32 bits en este formato/adapter,
                        ' así que el shape se falla explícitamente en vez de escribir un NIF corrupto.
                        ' Se chequea ANTES del loop: hacerlo después es inútil, porque los valores ya
                        ' truncados vuelven a caer dentro del rango válido (ver nota en el bloque de
                        ' verificación de abajo).
                        triCheckOk = False
                        failureDetails.AppendLine($"{shapeName}: zap export vertex count {nSurv} exceeds the {MaxUShortIndexableVerts}-vertex limit of 16-bit triangle indices — shape skipped (would corrupt the mesh)")
                        ' Copias locales antes del lambda (mismo patrón que el log de abajo): la lambda
                        ' captura por referencia y estas son variables del loop de shapes.
                        Dim ovfShapeName = shapeName
                        Dim ovfNSurv = nSurv
                        Logger.LogLazy(Function() $"[ZAP-EXPORT] '{ovfShapeName}' SKIPPED: nSurv={ovfNSurv} > {MaxUShortIndexableVerts} (16-bit triangle index overflow)")
                    Else
                        newTris = New List(Of NiflySharp.Structs.Triangle)(idxArr.Length \ 3)
                        provenance = New List(Of Integer)(idxArr.Length \ 3)
                        ' Máximo de los índices remapeados PRE-CAST. El chequeo de consistencia de abajo lee
                        ' los triángulos ya escritos (post-CUShort) y por eso no puede ver un overflow; éste sí.
                        Dim maxNewIdxPreCast As Integer = -1
                        For tr = 0 To idxArr.Length - 3 Step 3
                            ' Oculto por segmento/partición: el mismo descarte que hace el index filter
                            ' del render (Render.vb:2775), con la misma indexación tr\3.
                            If occl IsNot Nothing AndAlso (tr \ 3) < occl.Length AndAlso occl(tr \ 3) Then Continue For
                            Dim a = CInt(idxArr(tr)), b = CInt(idxArr(tr + 1)), c = CInt(idxArr(tr + 2))
                            If a < 0 OrElse a >= n OrElse b < 0 OrElse b >= n OrElse c < 0 OrElse c >= n Then Continue For
                            Dim na = oldToNew(a), nb = oldToNew(b), nc = oldToNew(c)
                            If na < 0 OrElse nb < 0 OrElse nc < 0 Then Continue For  ' triangle touched a dropped vertex
                            maxNewIdxPreCast = Math.Max(maxNewIdxPreCast, Math.Max(na, Math.Max(nb, nc)))
                            newTris.Add(New NiflySharp.Structs.Triangle(CUShort(na), CUShort(nb), CUShort(nc)))
                            provenance.Add(tr \ 3)
                        Next
                        ' Red de seguridad sobre los valores PRE-CAST (la guarda de nSurv de arriba ya debería
                        ' haber cubierto esto; si dispara, oldToNew produjo un índice fuera del rango de nSurv).
                        If maxNewIdxPreCast >= nSurv Then
                            triCheckOk = False
                            failureDetails.AppendLine($"{shapeName}: zap export remapped triangle index out of range before cast (maxIdx {maxNewIdxPreCast} >= {nSurv})")
                        End If
                    End If
                End If

                If needsCompaction AndAlso Not triCheckOk Then
                    ' Compaction produced an inconsistent shape — skip it rather than write a corrupt NIF.
                    destNif.RemoveShape_Manolo(clonedINiShape)
                    shapesFailed += 1
                    Continue For
                End If

                ' ── (1) LA PARTICIÓN SE REMAPEA ANTES DE ESCRIBIR LA GEOMETRÍA ──
                ' Éste es el orden de WM y no es indistinto: MorphingHelper.RemoveZaps TERMINA con
                ' RemapSkinPartitionTriangles (MorphingHelper.vb:521) y recién después el build llama
                ' a InjectToTrishape para publicar el shape. El remap reconstruye los TrianglesCopy de
                ' cada partición a partir de la topología VIEJA (PrepareTrueTriangles lee
                ' part.Triangles + VertexMap); si se hace después de haber reescrito el shape, ya no
                ' está leyendo el estado que esos datos describen.
                If conHuesos AndAlso needsCompaction AndAlso clonedINiShape.IsSkinned Then
                    Dim remapDictPre As New Dictionary(Of Integer, Integer)(nSurv)
                    For i = 0 To n - 1
                        If oldToNew(i) >= 0 Then remapDictPre(i) = oldToNew(i)
                    Next
                    Try
                        destNif.RemapSkinPartitionTriangles(clonedINiShape, remapDictPre)
                    Catch ex As Exception
                        shapesFailed += 1
                        failureDetails.AppendLine($"{shapeName}: could not remap the skin partition ({ex.Message})")
                        destNif.RemoveShape_Manolo(clonedINiShape)
                        Continue For
                    End Try
                End If

                ' ── (2) UNA SOLA PUBLICACIÓN, POR EL CAMINO CANÓNICO ──
                ' SkinningHelper.ApplyShapeGeometry hace ResizeVertices y escribe TODOS los campos por
                ' vértice + los triángulos con provenance. Es el punto que ya usan SplitShapeHelper y
                ' MergeShapesHelper, y el gemelo de InjectToTrishape. Escribir esto a mano acá fue el
                ' origen de los tres defectos que aparecieron en este export (UVs en cero, pesos en
                ' cero, partición desincronizada): cada campo olvidado es un campo destruido, porque
                ' ResizeVertices deja el vertex data íntegramente a cero.
                If newTris Is Nothing Then
                    ' Sin compactación la topología no cambia: se republican los triángulos del clon.
                    newTris = cloneAdapter.GetTriangles()
                    provenance = Nothing
                End If
                ' Compactación con el MISMO helper que usa SplitShapeHelper: filtra posiciones,
                ' normales, tangentes, bitangentes, UVs, colores, eye data Y pesos de skin con un
                ' solo mapa, así que no hay forma de olvidarse un campo.
                If needsCompaction Then
                    Dim sobrevivientes As New HashSet(Of Integer)()
                    For i = 0 To n - 1
                        If oldToNew(i) >= 0 Then sobrevivientes.Add(i)
                    Next
                    arrays = arrays.FilterByIndices(sobrevivientes)
                End If
                ' Posiciones y TBN los calcula este export (world-pose o bind) y pisan el snapshot.
                arrays.Positions = worldPos
                If hasN AndAlso cloneAdapter.HasNormals Then arrays.Normals = worldN
                If hasT AndAlso cloneAdapter.HasTangents Then arrays.Tangents = worldT
                If hasB AndAlso cloneAdapter.HasTangents Then arrays.Bitangents = worldB
                If Not (conHuesos AndAlso cloneAdapter.IsSkinned) Then arrays.Skinning = Nothing
                SkinningHelper.ApplyShapeGeometry(cloneAdapter, newTris, arrays,
                                                  If(provenance Is Nothing, Nothing, TriangleRemap.SameShape(provenance)))

                ' LOCKEDNORM al espacio nuevo. TERCER sitio que compacta vértices (los otros dos son el
                ' zap del build y el split del editor), y el clon se trae el `NiIntegersExtraData` del NIF
                ' fuente intacto: sin esto sale apuntando a los números del espacio VIEJO, o sea a otros
                ' vértices. Lo consume skee64 al recalcular normales tras un body morph.
                ' `oldToNew` YA es el `indexCollapse` del canónico (nifly NifFile.cpp:4328-4353): se
                ' dimensiona sobre el espacio viejo entero y los caídos valen −1.
                ' Corre incondicional —igual que UpdateBounds— y no sólo bajo `needsCompaction`: con 0
                ' zapeados el mapa es la identidad y el re-mapeo es un no-op exacto, así que no hay una
                ' rama que se pueda olvidar. LATENTE hoy: 3 shapes de los 10.071 NIF sueltos de SSE.
                cloneAdapter.RemapLockedNormalIndices(oldToNew)

                ' Bounds. El clon traía los del NIF fuente y ninguno de los dos caminos los deja
                ' válidos: unskinned reescribe los vértices en WORLD y cualquier compactación cambia
                ' la extensión. Un bounding mal puesto se paga con culling raro en el juego.
                cloneAdapter.UpdateBounds()

                If Logger.Enabled Then
                    Dim shapeNameLog = shapeName, nLog = n, nSurvLog = nSurv, dropLog = zappedCount
                    Dim triLog = If(newTris Is Nothing, -1, newTris.Count)
                    Logger.LogLazy(Function() $"[SCENE-EXPORT] '{shapeNameLog}' verts {nLog}→{nSurvLog} (dropped {dropLog}); tris escritos={triLog}")
                End If

                If conHuesos Then
                    ' El skin se CONSERVA. CloneShape ya trajo el árbol de huesos del NIF fuente al
                    ' destino deduplicando por nombre (FindBlockByName), así que varios shapes de NIF
                    ' distintos convergen a un solo esqueleto, y re-referenció la bone list del skin.
                    ' Lo único que queda es la partición: los setters del adapter NO la regeneran (es
                    ' el contrato explícito de IShapeGeometry), y tras compactar quedó describiendo
                    ' vértices que ya no existen.
                    ' Sólo hace falta regenerar la partición cuando cambió la TOPOLOGÍA. Reescribir
                    ' posiciones no la invalida: en SSE `NiSkinPartition.VertexData` es la MISMA lista
                    ' que la del BSTriShape (UpdateSkinPartitions termina con
                    ' `skinPart.SetVertexData(bsTriShape.VertexDataSSE)`), así que las posiciones
                    ' nuevas ya se ven desde la partición — medido en el export: delta 0,000 entre
                    ' ambas copias sin haberla regenerado.
                    ' ACÁ NO SE TOCA EL SKIN. Un FaceGeom bakeado por esta misma app —que funciona
                    ' en el juego— tiene shapes con vértices en WORLD y skinToBone = inv(boneWorld)
                    ' (cabeza, pelo) CONVIVIENDO con shapes en espacio LOCAL y skinToBone identidad
                    ' (pestañas, boca, ojos, cejas). Las dos formas son válidas y dependen de cómo
                    ' viene cada NIF fuente. Uniformarlas —forzar todo a world y reescribir todos los
                    ' skinToBone— fue un error: rompía justamente los que ya estaban bien.

                    ' ── (3) Y RECIÉN AHORA SE REGENERA LA PARTICIÓN ──
                    ' Mismo cierre que el build de WM (BuildingForm.vb:299): UpdateSkinPartitions
                    ' DESPUÉS de publicar la geometría. Los setters del adapter no la regeneran — es
                    ' el contrato explícito de IShapeGeometry — y NiSkinData ya quedó coherente porque
                    ' ApplyShapeGeometry pasó por SetSkinning, que llama a RebuildNiSkinData.
                    If needsCompaction AndAlso clonedINiShape.IsSkinned Then
                        Try
                            destNif.UpdateSkinPartitions(clonedINiShape)
                        Catch ex As Exception
                            shapesFailed += 1
                            failureDetails.AppendLine($"{shapeName}: could not rebuild the skin partition ({ex.Message})")
                            destNif.RemoveShape_Manolo(clonedINiShape)
                            Continue For
                        End Try
                    End If
                Else
                    ' Strip skin on the clone. For BSTriShape this clears the VertexAttribute.Skinned
                    ' flag (FinalizeData → CalcDataSizes excludes the bone weight/index bytes from the
                    ' per-vertex stream on save). For NiTriShape the setter is a no-op; the
                    ' SkinInstanceRef.Clear() below is what disables skinning in that family.
                    clonedINiShape.IsSkinned = False
                    clonedINiShape.SkinInstanceRef?.Clear()

                    ' UN BSDynamicTriShape SIN SKIN NO EXISTE EN VANILLA, y en esa combinación las
                    ' posiciones no quedan alcanzables por ningún lector estándar:
                    '   · el atributo Vertex viene APAGADO — igual que en el FaceGeom del CK, porque el
                    '     motor lee la posición del array dinámico y tenerla además en el estático
                    '     congela la cara (sin lip-sync; medido in-game 2026-07-11, ver
                    '     FaceGenBuildPipeline.EmitMorphedPositions). Por eso NiflySharp lo protege en
                    '     el setter de HasVertices, y hace bien.
                    '   · el vertexData estático sólo se repuebla al CARGAR, y ese camino está gateado
                    '     por tener skin: NifFile.PrepareData sale en `if (skinInst == null) continue`
                    '     antes de copiar Vertices→vertData. Sin skin, nadie lo llena.
                    ' Resultado medido sobre el export: vertexData 0/982 no-cero en cabeza, boca, ojos y
                    ' cejas. nifly C++ BSTriShape::UpdateRawVertices (Geometry.cpp:633) lee ESE array sin
                    ' ninguna rama para shapes dinámicos, y es de donde Outfit Studio saca la malla ⇒ no
                    ' aparece. NifSkope no lo exhibe porque para un dinámico toma la posición del array
                    ' dinámico (bsshape.cpp:104), así que ahí el defecto es invisible.
                    ' En un export unskinned no hay morph facial que preservar —la pose ya está horneada
                    ' en los vértices— así que el shape deja de ser dinámico: se declara el atributo y
                    ' se CONVIERTE el bloque a BSTriShape plano. Así el tipo, el descriptor y el lugar
                    ' donde está el dato dicen todos lo mismo, y el array dinámico duplicado desaparece.
                    ' Los tamaños y offsets no se tocan a mano: FinalizeData llama a CalcDataSizes por
                    ' shape antes de escribir (NifFile.cs:586) y los deriva de los flags.
                    Dim dynClone = TryCast(clonedINiShape, NiflySharp.Blocks.BSDynamicTriShape)
                    If dynClone IsNot Nothing AndAlso dynClone.VertexDesc IsNot Nothing Then
                        dynClone.VertexDesc.VertexAttributes =
                            dynClone.VertexDesc.VertexAttributes Or NiflySharp.Enums.VertexAttribute.Vertex
                        Dim plainClone = RecortarABSTriShape(destNif, dynClone)
                        If plainClone Is Nothing OrElse Not destNif.ReplaceBlock(dynClone, plainClone) Then
                            Throw New Exception("could not convert the BSDynamicTriShape to BSTriShape")
                        End If
                        clonedINiShape = plainClone
                    End If
                End If

                ' ── EL FLAG 'Skinned' DEL SHADER TIENE QUE COINCIDIR CON EL SKIN REAL DEL SHAPE ──
                ' El shader lleva su PROPIO bit Skinned (bit 1 de ShaderPropertyFlags1), INDEPENDIENTE
                ' del atributo de vértice (IsSkinned) y del SkinInstanceRef. La rama unskinned de arriba
                ' limpia esos dos y NO tocaba éste, así que el shape salía sin datos de skin pero con el
                ' shader diciéndole al motor que los bindee. FO4 lo carga y CRASHEA AL ESCRITORIO.
                ' MEDIDO: los 173 loadscreens vanilla tienen el bit en 0 y sus flags son idénticos a los
                ' que emitíamos salvo por ese +2 exacto (vanilla 2151678465 / nuestro 2151678467,
                ' vanilla 2151678593 / nuestro 2151678595, vanilla 2151679489 / nuestro 2151679491).
                ' Un export SKINNED del mismo NPC no crasheaba justamente porque ahí el bit sí decía
                ' la verdad.
                ' El predicado es el estado REAL del clon, no la opción del diálogo: con Skinned=True un
                ' shape que igual no tiene skin (un prop) debe quedar con el bit en 0. Va acá, después de
                ' la rama de skin Y de la conversión BSDynamicTriShape→BSTriShape, para leer el estado
                ' final. SetFlagSF1 despacha por juego según la versión del NIF (SK / FO4), y el valor
                ' del flag se toma del enum de CADA juego en vez de asumir que comparten el bit.
#If DEBUG Then
                ' CierreEnLoteNpcGate --mode export-scene [export-partitions]'s directed mutant: the first two partitions' body parts swapped
                If NpcGateMutant.Activo("export-partitions-swapped") Then
                    Dim dis = destNif.GetBlock(Of NiflySharp.Blocks.BSDismemberSkinInstance)(clonedINiShape.SkinInstanceRef)
                    If dis?.Partitions IsNot Nothing AndAlso dis.Partitions.Count > 1 Then
                        Dim primera = dis.Partitions(0)
                        dis.Partitions(0) = dis.Partitions(1) : dis.Partitions(1) = primera
                    End If
                End If
#End If
                Dim clonedShader = destNif.GetShader(clonedINiShape)
                If clonedShader IsNot Nothing Then
                    Dim skinnedFlag As UInteger =
                        If(IsFallout4Target(destVersion),
                           CUInt(NiflySharp.Enums.Fallout4ShaderPropertyFlags1.Skinned),
                           CUInt(NiflySharp.Enums.SkyrimShaderPropertyFlags1.Skinned))
                    NiflySharp.Helpers.ShaderHelper.SetFlagSF1(clonedShader, skinnedFlag, clonedINiShape.IsSkinned)
                End If

                ' Repunte de la cara. Va DESPUÉS de toda la escritura de geometría porque sólo toca el
                ' shader + el BSShaderTextureSet; el gate por shader-type vive adentro (no todo head part
                ' califica).
                ' Se le pasa el material que el RENDER ya resolvió para este shape (cadena TXST/FTST +
                ' MNAM-BGSM + tints + palette). Sin él, el repunte de abajo es INERTE en FO4: el shape sigue
                ' nombrando su .bgsm y al aplicarlo el motor reemplaza el texture set entero. No hay que
                ' re-resolver nada — el preview ya lo hizo para dibujar este mismo shape.
                If opts.RepointFaceTextures Then
                    Dim cara = FaceTextureRepointer.Repoint(destNif, clonedINiShape, facePlan, opts.FoldFaceOverlays,
                                                            srcRenderable.ShapeMaterial?.material)
                    If cara.SinHornear <> FaceTextureRepointer.CaraSinHorneado.Hecha Then caraSinHornear = TextoDeLaCaraSinHornear(cara.SinHornear)
                    If cara.Repointed AndAlso facePlan?.CambioSinHornear IsNot Nothing Then caraEditada = TextoDeLaCaraEditada
                End If

                ' Material resuelto al shader. Va DESPUÉS del repunte porque en FO4 los dos escriben el
                ' MISMO shader inline y el repunte ya transcribe el de la cara; el writer descarta la cara
                ' por su cuenta (gate Facegen), así que ningún shape pasa dos veces por la transcripción.
                ' En FO4 alcanza a TODA shape, no sólo a la piel: sin cortar el link al .bgsm el motor
                ' reemplaza el material entero y el color del NPC no llega al juego (era el caso del PELO).
                ' En SSE también (22-dic): la vista dibuja las texturas y los colores que resolvió para el NPC. Ver ShapeMaterialTranscriber.
                ' Se lee la MaterialData de la mesh, no el ShapeMaterial pelado: es la que tiene el
                ' "ya está" del tono horneado (SkinToneBaked), o sea exactamente lo que el render miró para
                ' decidir si tintaba este shape.
                ' Las capas de OVERLAY (tatuajes) NO pasan por acá y NO se exportan, en ninguno de los dos
                ' juegos: no son geometría sino un pase de material extra sobre el MISMO VAO
                ' (Render.RenderOverlayLayer), con una MaterialData transitoria que no vive en model.meshes.
                ' Lo que se exporta es el shape BASE, y el tono que se le escribe es el de su piel — correcto.
                If opts.WriteSkinTone Then
                    Dim matData = mesh.MeshData.Material
                    Select Case ShapeMaterialTranscriber.Apply(destNif, clonedINiShape,
                                                           matData?.MaterialBase,
                                                           matData IsNot Nothing AndAlso matData.SkinToneBaked)
                        Case ShapeMaterialTranscriber.Outcome.Written
                            skinToneWritten += 1
                        Case ShapeMaterialTranscriber.Outcome.SkippedShaderType
                            skinToneSkipped += 1
                            skinToneSkippedDetails.AppendLine($"{shapeName}: skin material but the shape's shader type is not Skin Tint — the NIF has no field to carry the tone there, shader left as-is")
                    End Select
                End If

                ' The rest the view shows (23-dec-2026): the file does not take the root whose graph drives these controllers.
                Dim sinReposo = mesh.EscribirElReposo(destNif, clonedINiShape)
                If sinReposo.Count > 0 Then
                    armadoAvisos.AppendLine($"{shapeName}: the file cannot hold the view's {String.Join(", ", sinReposo)} at rest")
                    nArmadoAvisos += 1
                End If

                mesh.EscribirElBorde(destNif, clonedINiShape)

                Dim sinPase = DarPaseDelJuego(destNif, clonedINiShape, mesh)
                If sinPase IsNot Nothing Then
                    shapesFailed += 1
                    failureDetails.AppendLine($"{shapeName}: {sinPase}")
                    destNif.RemoveShape_Manolo(clonedINiShape)
                    Continue For
                End If

                shapesWritten += 1
                destIdx += 1
                If conHuesos Then
                    armado.Add(New PiezaExportada(clonedINiShape, shapeName, srcRenderable.ShapeBones,
                                                  If(reposo.HasValue, reposo.Value.Huesos, Nothing), If(reposo.HasValue, reposo.Value.Geometria, Nothing)))
                    If correccion IsNot Nothing Then escalaHorneada.AppendLine($"{shapeName}: Body weight/neck/sculpt scaling baked into the vertices at rest") : nEscalaHorneada += 1
                    ' What a NiBillboardNode turns is written at the rest of its file, without the node above it: nothing turns it in the game (rev-175, 31-dec-2026).
                    Dim gira = mesh.TurnsToTheCamera
#If DEBUG Then
                    ' CierreEnLoteNpcGate --mode export-scene [export-turning-notice]'s directed mutant: the shape written still, and nobody told
                    If NpcGateMutant.Activo("export-turning-silent") Then gira = False
#End If
                    If gira Then armadoAvisos.AppendLine($"{shapeName}: {QuedaQuieta}") : nArmadoAvisos += 1
                End If
                nombresEscritos.Add(shapeName)
                escritas.Add((mesh, shapeName))
            Catch ex As Exception
                shapesFailed += 1
                failureDetails.AppendLine($"{shapeName}: {ex.Message}")
            End Try
        Next

        If shapesWritten = 0 Then
            Return New ExportResult With {
                .ShapesWritten = 0,
                .ShapesFailed = shapesFailed,
                .FailureDetails = failureDetails.ToString(),
                .SaveError = Nothing,
                .SkinToneWritten = skinToneWritten,
                .SkinToneSkipped = skinToneSkipped,
                .SkinToneSkippedDetails = skinToneSkippedDetails.ToString()
            }
        End If


        If armado.Count > 0 Then ArmarComoLaVista(destNif, armado, armadoAvisos, nArmadoAvisos)
        If Not opts.Skinned AndAlso armado.Count > 0 Then TrabarLosHuesos(destNif, armado)

        ' Drop unreferenced BSSkin_Instance / BSSkin_BoneData / NiSkinInstance / NiSkinData /
        ' NiSkinPartition blocks orphaned by the cleared SkinInstanceRefs.
        Try
            destNif.RemoveUnreferencedBlocks()
        Catch
        End Try

        ' Locator del menú de carga. VA ACÁ: después del RemoveUnreferencedBlocks (índices finales) y
        ' antes del Save. La precondición se revalida en vez de confiar en el diálogo —el exporter
        ' también se llama sin él— y se pregunta por la versión que se va a ESCRIBIR, no por el toggle
        ' de juego. El skin NO entra en la precondición: el nodo es un locator inerte y el destino
        ' habitual (STAT) es sólo el caso vanilla, no una restricción del formato.
        Dim loadScreenNodeError As String = Nothing
        If opts.AddLoadScreenNode Then
            If Not IsFallout4Target(destVersion) Then
                loadScreenNodeError = $"'{LoadScreenZoomTargetName}' not written: the node only exists in Fallout 4, and the export target is {DescribeVersion(destVersion)}."
            Else
                ' El diálogo manda lo que el usuario tuvo a la vista. Sin eso (caller headless) se arma
                ' el default con la MISMA función con la que el diálogo arma el suyo.
                ' En un export SKINNED ese bbox sigue siendo el del modelo POSADO (es lo que mide
                ' MeasureBakedBounds), mientras que los vértices que se escriben quedan en su espacio de
                ' bind. La posición default es entonces aproximada; el usuario la corrige en el diálogo.
                Dim placement = opts.LoadScreenNodePlacement
                If placement Is Nothing Then
                    Dim measured = MeasureBakedBounds(meshes, opts.IncludeHelperShapes)
                    If Not measured.IsUsable Then
                        loadScreenNodeError = $"'{LoadScreenZoomTargetName}' not written: no exported vertex to measure the model from."
                    Else
                        placement = New LoadScreenNodePlacement With {
                            .Position = measured.ZoomTargetAt(LoadScreenZoomHeightFraction)
                        }
                    End If
                End If

                If loadScreenNodeError Is Nothing Then
                    Try
                        If AddLoadScreenZoomTarget(destNif, placement) Then
                            Dim p = placement
                            Logger.LogLazy(Function() $"[SCENE-EXPORT] {LoadScreenZoomTargetName} en ({p.Position.X:F2}, {p.Position.Y:F2}, {p.Position.Z:F2}) rot=({p.RotationDegrees.X:F1}, {p.RotationDegrees.Y:F1}, {p.RotationDegrees.Z:F1}) scale={p.Scale:F3}")
                        Else
                            loadScreenNodeError = $"'{LoadScreenZoomTargetName}' not written: the destination NIF has no root node to attach it to."
                        End If
                    Catch ex As Exception
                        loadScreenNodeError = $"'{LoadScreenZoomTargetName}' not written: {ex.Message}"
                    End Try
                End If
            End If
        End If

        Try
            ' Con copia: exportación a una ruta que eligió el usuario, no salida de horneado.
            destNif.Save_As_Manolo_ConCopia(outPath, Overwrite:=True)
        Catch ex As Exception
            Return New ExportResult With {
                .ShapesWritten = shapesWritten,
                .ShapesFailed = shapesFailed,
                .FailureDetails = failureDetails.ToString(),
                .ArmadoAvisos = nArmadoAvisos,
                .ArmadoDetails = armadoAvisos.ToString(),
                .EscalaHorneada = nEscalaHorneada,
                .EscalaHorneadaDetails = escalaHorneada.ToString(),
                .SaveError = ex.Message,
                .SkinToneWritten = skinToneWritten,
                .SkinToneSkipped = skinToneSkipped,
                .SkinToneSkippedDetails = skinToneSkippedDetails.ToString()
            }
        End Try

        Return New ExportResult With {
            .ShapesWritten = shapesWritten,
            .ShapesFailed = shapesFailed,
            .FailureDetails = failureDetails.ToString(),
            .SaveError = Nothing,
            .SkinToneWritten = skinToneWritten,
            .SkinToneSkipped = skinToneSkipped,
            .SkinToneSkippedDetails = skinToneSkippedDetails.ToString(),
            .LoadScreenNodeError = loadScreenNodeError,
            .Escritas = escritas,
            .ArmadoAvisos = nArmadoAvisos,
            .ArmadoDetails = armadoAvisos.ToString(),
            .EscalaHorneada = nEscalaHorneada,
            .EscalaHorneadaDetails = escalaHorneada.ToString(),
            .CaraSinHornear = caraSinHornear,
            .CaraEditada = caraEditada,
            .ConShaderDeHabilidad = escritas.Any(Function(e) e.Malla.MeshData.Shape.NifContent.ShowsActorShader)
        }
    End Function

    ''' <summary>The notice of a face edited and not baked (user decision 23-dec-2026: the same export, with a notice).</summary>
    Private Const TextoDeLaCaraEditada As String = "The face texture is the last baked one, not the one in the view. Bake the NPC and export again to get it."

    ''' <summary>The notice of a face whose baked textures are not installed (user decision 22-dec-2026: «the race's face, with a notice»).</summary>
    Private Shared Function TextoDeLaCaraSinHornear(que As FaceTextureRepointer.CaraSinHorneado) As String
        If que = FaceTextureRepointer.CaraSinHorneado.SinOverlays Then
            Return "The baked face overlays of this NPC are not installed: the face was exported without them. Bake the NPC and export again to include them."
        End If
        Return "This NPC's face has no baked FaceGen textures installed: it was exported with the game's face textures, without the NPC's tints. Bake the NPC and export again for the exact face."
    End Function

End Class
