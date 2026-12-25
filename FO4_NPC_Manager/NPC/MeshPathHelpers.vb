Imports FO4_Base_Library

''' <summary>
''' Path normalization helpers for FilesDictionary lookups of mesh files.
''' App-specific (NPC_Manager) but reusable by both the render path (MainForm) and the
''' offline bake (FaceGenBuilder).
'''
''' HDPT.MeshPath / RACE.SkeletonPath / etc. are stored in records without the "Meshes\"
''' prefix and with mixed casing. FilesDictionary keys are lowercase + "meshes\"-prefixed.
''' These helpers centralize the conversion and the "_facebones.nif" sibling lookup so the
''' render and bake never drift on this convention.
''' </summary>
Public Module MeshPathHelpers

    ''' <summary>Normalize a raw mesh path for FilesDictionary lookup. Delegates to the shared
    ''' game-relative normalizer (same one behind <c>CorrectMaterialPath</c>/<c>CorrectTexturePath</c>)
    ''' so meshes, materials and textures all strip absolute build-machine prefixes identically —
    ''' e.g. Far Harbor's VRRetriever ARMA ships MOD2 as
    ''' "c:\projects\fallout4\build\pc\data\meshes\actors\dlc03\vrretriever\...", which must resolve
    ''' to "meshes\actors\dlc03\vrretriever\...". Empty/whitespace input returns "".</summary>
    ''' <summary>Una ruta ABSOLUTA del disco a la ruta RELATIVA que el record lleva: lo que va en un
    ''' <c>MODL</c>/<c>NAM1</c> es relativo a <c>Data\Meshes</c>. Si la ruta no pasa por una carpeta
    ''' <c>meshes</c>, se devuelve el nombre del archivo — mejor eso que una ruta absoluta escrita en un
    ''' record, que en la máquina de otro no existe.</summary>
    Public Function RelativaAMeshes(rutaAbsoluta As String) As String
        If String.IsNullOrWhiteSpace(rutaAbsoluta) Then Return ""
        Dim p = rutaAbsoluta.Replace("/"c, "\"c)
        Dim marca = "\meshes\"
        Dim i = p.ToLowerInvariant().LastIndexOf(marca)
        If i >= 0 Then Return p.Substring(i + marca.Length)
        Return IO.Path.GetFileName(p)
    End Function

    Public Function NormalizeMeshKey(rawPath As String) As String
        Return FO4UnifiedMaterial_Class.CorrectMeshPath(rawPath)
    End Function

    ''' <summary>Look for a `_facebones.nif` sibling of the given normalized mesh key.
    ''' Vanilla FO4 ships every face mesh in two flavours:
    '''   <c>&lt;mesh&gt;.nif</c>           — skinned to body bones only.
    '''   <c>&lt;mesh&gt;_facebones.nif</c> — same mesh skinned to face bones (Jaw/Cheek/Eyelid/etc.).
    ''' Neither the engine nor the CK draws the second one: it is the input of the vertices of the first.
    ''' This only answers whether the FILE is there (its key, or ""); whether it is used is the caller's rule:
    ''' a head part's <see cref="FaceBonesDeHeadPart"/>, a garment's «Has FaceBones Model» (NpcMeshCollector).</summary>
    Public Function TryGetFaceBonesVariant(meshKey As String) As String
        If String.IsNullOrEmpty(meshKey) Then Return ""
        If Not meshKey.EndsWith(".nif", StringComparison.OrdinalIgnoreCase) Then Return ""
        Dim candidate = String.Concat(meshKey.AsSpan(0, meshKey.Length - 4), "_facebones.nif")
        If FilesDictionary_class.Dictionary.ContainsKey(candidate) Then Return candidate
        Return ""
    End Function

    ''' <summary>The <c>_faceBones</c> that feeds a head part of an NPC of <paramref name="raza"/>, or "": the CK builds model A (the
    ''' <c>_faceBones</c> head with the FMRS) only when the race has Flags 2 bit 18 «Has Facial Rig» (CK <c>0x140AB404E..405A</c> -&gt;
    ''' <c>0x140AB418F</c>); without it the exporter gets a null source (CK <c>0x140AB42D9..E9</c>) and the head stays as model B, the plain mesh
    ''' with the chargen morphs (CK <c>0x140ED85F0</c> applies them to both models: <c>0x140ED8899..8AD</c> does not read the flag of A). The one
    ''' place of that rule, for the view, the bake and the CLI. Garments do not ask it (<c>AttachSkinnedObject</c>, FO4 <c>0x14035EA12..A4B</c>).</summary>
    Public Function FaceBonesDeHeadPart(raza As Canon.IRace, meshKey As String) As String
        Dim r = TryCast(raza, Canon.RaceFO4)
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode facebones [head-no-rig] directed mutant: the race's flag ignored (the code of before 23-dec-2026)
        If r IsNot Nothing AndAlso NpcGateMutant.Activo("fb-rig-flag-ignored") Then Return TryGetFaceBonesVariant(meshKey)
#End If
        If r Is Nothing OrElse Not r.DataFlags2HasFacialRig Then Return ""
        Return TryGetFaceBonesVariant(meshKey)
    End Function

    ''' <summary>Load the bytes for an already-normalized FilesDictionary key. Returns Nothing if the
    ''' key is empty/absent, the file is smaller than <paramref name="minBytes"/>, or reading it throws.
    ''' Centralizes the TryGetValue + GetBytes + size-check pattern shared by the skeleton resolvers
    ''' (FaceSkeletonResolver, BodyPartSkeletonResolver) and the TRI resolvers. Normalize the path first
    ''' with <see cref="NormalizeMeshKey"/>. <paramref name="minBytes"/> defaults to 1 (reject only empty
    ''' files); pass a larger value where the caller needs a minimum header size (e.g. 8 for a TRI magic).</summary>
    Public Function TryLoadMeshBytes(normalizedKey As String, Optional minBytes As Integer = 1) As Byte()
        If String.IsNullOrEmpty(normalizedKey) Then Return Nothing
        Dim loc As FilesDictionary_class.File_Location = Nothing
        If Not FilesDictionary_class.Dictionary.TryGetValue(normalizedKey, loc) Then Return Nothing
        Try
            Dim bytes = loc.GetBytes()
            If bytes Is Nothing OrElse bytes.Length < minBytes Then Return Nothing
            Return bytes
        Catch ex As Exception
            Logger.LogLazy(Function() $"[MESH-LOAD] '{normalizedKey}' read failed: {ex.GetType().Name}: {ex.Message}")
            Return Nothing
        End Try
    End Function

    ''' <summary>Read the "BODYTRI" NiStringExtraData path from a shape's NIF. Returns the raw stored
    ''' path ("" if absent — caller normalizes). <paramref name="includeShapeLevel"/>=True scans the
    ''' shape's own extra data first then the loaded model's root (NpcMorphResolver's fallback); =False reads the
    ''' LOADED MODEL'S ROOT ONLY, mirroring LooksMenu's BodyMorphProcessor::Process (BodyMorphInterface.cpp:1350-1356,
    ''' *root then GetExtraData) which BodySlideTriResolver replicates - the root is Nifcontent_Class_Manolo.ExtraDataDeRaizCargada's
    ''' (S6 audit r3 au-25). Centralizes the scan loop that used to live duplicated in
    ''' both resolvers; the includeShapeLevel flag preserves their (intentionally different) scopes.</summary>
    Public Function ReadBodyTriPath(shape As IRenderableShape, includeShapeLevel As Boolean) As String
        If shape Is Nothing OrElse shape.NifContent Is Nothing OrElse shape.NifContent.Blocks Is Nothing Then Return ""

        ' (a) Shape-level extra data — only when the caller opts in. S6 audit r2 au-15 (user decision of 5-dec-2026, "leer como RaceMenu";
        ' chapter closed, touched with the user's approval for this only): skee reads BODYTRI from the LOADED 3D (BodyMorphInterface.cpp:694-698);
        ' a shape Skyrim SE's loader converted carries no extra data (V10 c) - the one owner, Nifcontent_Class_Manolo.ExtraDataAfterLoad.
        ' S6 audit r3 au-25: each object's BODYTRI is the engine's GetExtraData (the first of its list, names folding case) then the cast
        ' (F4EE BodyMorphProcessor::Process, BodyMorphInterface.cpp:1356-1360: GetExtraData, DYNAMIC_CAST to NiStringExtraData) - the one
        ' owner, Nifcontent_Class_Manolo.ExtraDataDeNombre (it also asks ExtraDataAfterLoad).
        Dim nif = shape.NifContent
        If includeShapeLevel Then
            Dim sd = TryCast(nif.ExtraDataDeNombre(TryCast(shape.NifShape, NiflySharp.Blocks.NiObjectNET), "BODYTRI"), NiflySharp.Blocks.NiStringExtraData)
            If sd IsNot Nothing Then Return If(sd.StringData?.String, "")
        End If

        ' (b) The loaded model's root - F4EE's *root (BodyMorphProcessor::Process, BodyMorphInterface.cpp:1350-1356). S6 audit r3 au-25
        ' (coordinator 6-dec-2026, under the user's "leer como RaceMenu/LooksMenu"): the one owner, Nifcontent_Class_Manolo.ExtraDataDeRaizCargada
        ' (the file's root the model loader keeps, GameAttachLaw.LoaderKeptRoot; a new node the loader builds carries no extra data) - not
        ' the first NiNode of the block list.
        Dim raizTri = TryCast(nif.ExtraDataDeRaizCargada("BODYTRI"), NiflySharp.Blocks.NiStringExtraData)
        Return If(raizTri?.StringData?.String, "")
    End Function

    ''' <summary>Walk the LOADED SCENE in skee's order for the first object carrying a <c>NiStringExtraData</c> named "BODYTRI" and
    ''' return its stored path ("" if none). This is the SSE (RaceMenu / skee64) resolution: skee64's
    ''' <c>MorphCache::ApplyMorphs</c> (SKSE64Plugins skee64/BodyMorphInterface.cpp:690) does
    ''' <c>VisitObjects(rootNode, …)</c> — it walks the WHOLE subtree in pre-order and takes the FIRST object carrying a
    ''' BODYTRI extra-data, NOT just the root. This is required because BodySlide/OutfitStudio attaches
    ''' BODYTRI to a NiShape (not the root) for Skyrim/SSE builds, while it uses the root only for
    ''' FO4/FO4VR/FO76 (BodySlideApp.cpp: AddTriData toRoot=true for FO4, per-shape for SSE). The walk is
    ''' Nifcontent_Class_Manolo.ObjetosEnOrdenDeEscenaCargada (S6 audit r3 au-24), not the file's block order. FO4 (F4EE
    ''' BodyMorphProcessor::Process, root->GetExtraData) stays root-only via
    ''' <see cref="ReadBodyTriPath"/>; this method is the SSE-faithful counterpart.
    '''
    ''' <paramref name="foundOwner"/> receives a short description of where the BODYTRI was found
    ''' (block index + owning shape name if it sits on a shape, "&lt;root&gt;" if on the root node) for
    ''' diagnostics; "" when none was found.
    ''' <paramref name="triCarga"/>: does the TRI of a stored path load (the caller's cache, BodySlideTriResolver.LoadPirt) - skee keeps
    ''' walking past a BODYTRI whose TRI its cache does not hold after CacheFile (BodyMorphInterface.cpp:700-706, :791); Nothing = the first
    ''' BODYTRI string of the walk.</summary>
    Public Function ScanBodyTriAnywhere(shape As IRenderableShape, ByRef foundOwner As String, Optional triCarga As Func(Of String, Boolean) = Nothing) As String
        foundOwner = ""
        If shape Is Nothing OrElse shape.NifContent Is Nothing OrElse shape.NifContent.Blocks Is Nothing Then Return ""
        Dim blocks = shape.NifContent.Blocks

        ' S6 audit r2 au-15 (user decision of 5-dec-2026, "leer como RaceMenu"; chapter closed, touched with the user's approval for this
        ' only): skee takes it from the LOADED 3D (BodyMorphInterface.cpp:694-698); a block hung only from objects Skyrim SE's loader leaves
        ' without extra data (a converted shape, V10 c) is not there - the one owner, Nifcontent_Class_Manolo.ExtraDataAfterLoad. A block no
        ' object hangs is not in the loaded 3D either (coordinator 5-dec-2026, under the same approval): it is read only through an object
        ' that carries its extra data after the load.
        ' S6 audit r3 au-24: skee's walk (MorphCache::ApplyMorphs, BodyMorphInterface.cpp:694-708) is VisitObjects from the root - the loaded
        ' scene's objects in pre-order, not the file's block order - and the first object whose BODYTRI is a NiStringExtraData whose TRI
        ' loads gives the path (the functor :697-709: ni_cast, CreateTRIPath, CacheFile, m_data.find; not loaded - the walk goes on): the one
        ' owner, Nifcontent_Class_Manolo.PrimeraExtraDataDeEscenaCargada.
        Dim nif = shape.NifContent
        Dim hallado = nif.PrimeraExtraDataDeEscenaCargada("BODYTRI",
            Function(ed)
                Dim sd = TryCast(ed, NiflySharp.Blocks.NiStringExtraData)
                Return sd IsNot Nothing AndAlso (triCarga Is Nothing OrElse triCarga(If(sd.StringData?.String, "")))
            End Function)
        If hallado.Dato Is Nothing Then Return ""
        Dim bodyTri = If(DirectCast(hallado.Dato, NiflySharp.Blocks.NiStringExtraData).StringData?.String, "")

        ' Where it was found (diagnostics only, gated behind Logger.Enabled): the block and the object of the walk that carries it - the
        ' model's root, a shape, or another node.
        If Logger.Enabled Then
            Dim duenio = hallado.Objeto
            Dim owner As String
            If duenio Is nif.GetRootNode() Then
                owner = "<root>"
            ElseIf TypeOf duenio Is NiflySharp.INiShape Then
                owner = $"shape '{If(duenio.Name?.String, "")}'"
            Else
                owner = $"{duenio.GetType().Name} '{If(duenio.Name?.String, "")}'"
            End If
            foundOwner = $"block#{blocks.IndexOf(hallado.Dato)} on {owner}"
        End If
        Return bodyTri
    End Function
End Module
