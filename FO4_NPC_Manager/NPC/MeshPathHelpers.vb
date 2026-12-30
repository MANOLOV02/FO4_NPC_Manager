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

    ''' <summary>The BODYTRI path of a shape's NIF ("" if absent - the caller normalizes) as NpcMorphResolver's fallback reads it: the shape's own extra
    ''' data first, then the loaded model's root (BodyTriLaw.DeLaRaiz, the F4EE reading). The body morphs' own reading, by game, is BodyTriLaw.De.
    ''' S6 audit r2 au-15 (user decision of 5-dec-2026, "leer como RaceMenu"; chapter closed, touched with the user's approval for this only): a shape Skyrim
    ''' SE's loader converted carries no extra data (V10 c) - the one owner, Nifcontent_Class_Manolo.ExtraDataDeNombre (it asks ExtraDataAfterLoad; the
    ''' first of the object's list, names folding case, S6 audit r3 au-25).</summary>
    Public Function ReadBodyTriPath(shape As IRenderableShape) As String
        Dim nif = shape?.NifContent
        If nif?.Blocks Is Nothing Then Return ""
        Dim sd = TryCast(nif.ExtraDataDeNombre(TryCast(shape.NifShape, NiflySharp.Blocks.NiObjectNET), BodyTriLaw.Nombre), NiflySharp.Blocks.NiStringExtraData)
        If sd IsNot Nothing Then Return If(sd.StringData?.String, "")
        Return If(BodyTriLaw.RutaDe(nif.ExtraDataDeRaizCargada(BodyTriLaw.Nombre)), "")
    End Function
End Module
