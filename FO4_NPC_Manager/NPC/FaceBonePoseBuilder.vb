Imports FO4_Base_Library
Imports FO4_Base_Library.Canon.CanonInterpretacion

''' <summary>
''' Reusable FMRS → face-bone pose builder. Builds a <see cref="Poses_class"/> of per-bone
''' deltas from the NPC's FMRI/FMRS subrecords, the race's FacialBoneRegions JSON, and FMIN.
'''
''' App-specific (NPC_Manager). Both the render path (MainForm.BuildFaceBoneTransforms) and
''' the offline bake (FaceGenBuilder) consume this so the FMRS math lives in one place.
''' </summary>
Public Module FaceBonePoseBuilder

    ''' <summary>The face bones' Morph layer of a Fallout 4 NPC, as the engine builds it (pre-S7 FMRS, decision of the user of 13-dic: «como el
    ''' juego»; the law is FO4_Base_Library.FaceMorphBoneLaw, one seat for the view, the bake and the CLI - the CK gives the same bits).
    ''' <list type="number">
    ''' <item>The NPC's regions (FMRI / FMRS of the record, LooksMenu's preset already folded in by the overlay) in the order the engine walks
    ''' its region table: FaceMorphBoneLaw.OrdenDeLaCarga over the FMRI in the record's order (a repeated FMRI keeps its place and takes the
    ''' last values, FO4 0x1403FD590). ⛔ With a preset this is the LOAD's law on the shadow record (decision (A) of the coordinator, 13-dic, over
    ''' P-GUARDADO of 5-dic: the ESP is saved with what is seen, RENDER == BAKE == what the game loads from the saved ESP); a LIVE preset of F4EE
    ''' clears the NPC's table keeping its capacity and inserts in strcmp order (CharGenInterface.cpp:399-423), which on a table of another
    ''' capacity can change the last bit of a bone with 3 or more regions.</item>
    ''' <item>Per region the race's table declares (no region skipped: the engine has no threshold), per bone of it: the lerp FO4 0x1403FDC40
    ''' (FaceMorphBoneLaw.LerpDeRegion, the rotation to radians per region) times FMIN as the record has it (FO4 0x140654E20: 1,0 without FMIN; no
    ''' «&lt;= 0 -&gt; 1» rule), summed in float32 (FO4 0x1403FD640).</item>
    ''' <item>A bone whose 9 sums are all 0 is left alone (FO4 0x14065F753..7CE: no entry). Else its layer is M_F = diag(1 + s) · (Ry · Rx · Rz)
    ''' (FaceMorphBoneLaw.MatrizDelHueso: the Euler FO4 0x1416B90C0 and the scale by rows 0x1417A2740) as PoseTransformData.Filas, and the
    ''' translation p.</item>
    ''' </list>
    ''' Before (gone): a region with every value below 1e-4 was skipped, the rotation was summed in degrees and built with the app's
    ''' EulerXYZToMatrix33 (another order) and round-tripped through axis-angle, the scale went by columns (R · diag(1 + s)), and FMIN &lt;= 0
    ''' became 1. Returns Nothing when no bone is touched.</summary>
    ''' <param name="npcData">Parsed NPC_Data with FaceMorphs (FMRI/FMRS) and FacialMorphIntensity, with any LooksMenu overlay applied.</param>
    ''' <param name="regionsFile">The race's FacialBoneRegions table used to resolve the FMRI (NpcMorphPoseResolver.GetFacialBoneRegionsForFmriResolution).</param>
    Public Function BuildFaceBoneTransforms(npcData As NPC_Data,
                                             regionsFile As FacialBoneRegionsFile) As Poses_class
        If npcData Is Nothing OrElse regionsFile Is Nothing Then Return Nothing
        Dim npcFo4 = TryCast(npcData.Record, Canon.NpcFO4)
        If npcFo4 Is Nothing OrElse npcFo4.FaceMorphs.Count = 0 Then Return Nothing
        Dim fmin = npcData.Record.IntensidadDeMorfoFacial()

        Dim regiones = npcFo4.FaceMorphs.Select(Function(fm) (fm.FaceMorphIndex, New Single() {fm.ValuesPositionX, fm.ValuesPositionY, fm.ValuesPositionZ,
                                                                                    fm.ValuesRotationX, fm.ValuesRotationY, fm.ValuesRotationZ, fm.ValuesScale})).ToList()
        For Each r In regiones
            Dim region As FacialBoneRegion = Nothing
            If regionsFile.Regions.TryGetValue(r.Item1, region) Then
                For Each be In region.Bones : AnotarFueraDeRango(r.Item2) : Next
            End If
        Next
        Dim acc = FaceMorphBoneLaw.HuesosDelNpc(regiones.Select(Function(r) (r.Item1, r.Item2)), regionsFile, fmin)

        Dim pose As New Poses_class With {
            .Name = "FMRS Face Morph",
            .Source = Poses_class.Pose_Source_Enum.WardrobeManager,
            .Transforms = New Dictionary(Of String, PoseTransformData)(StringComparer.OrdinalIgnoreCase)
        }
        For Each kv In acc
            Dim s9 = kv.Value
            If Not FaceMorphBoneLaw.ElBloqueLoToca(s9) Then Continue For
            pose.Transforms(kv.Key) = New PoseTransformData With {
                .X = s9.PX, .Y = s9.PY, .Z = s9.PZ,
                .Filas = FaceMorphBoneLaw.MatrizDelHueso(s9)
            }
        Next
        If pose.Transforms.Count = 0 Then Return Nothing
        Return pose
    End Function

    ' pre-S7 paso 11 (F1-H4 unidad 5): ComputeNeckNnamScale went to the library as FO4_Base_Library.BoneScaleArray.NnamDelActor, with the
    ' exe's law (re\paso11\nnam_ley.md): no «FMIN <= 0 -> 1», the sex's neck region by the key, the NPC's last value or the region's
    ' Defaults, the raw NNAM without a neck region, and an addition to the Neck entry of the skin's scale array, not a factor of a pose.

    ''' <summary>DIAGNOSTICO de alcance del clamp (no altera el resultado): cuantas veces el clamp
    ''' EFECTIVAMENTE cambio el valor. El motor NO clampea (no hay minss/maxss en FUN_1403fdc40 ni en
    ''' FUN_14041B210), asi que este clamp es una divergencia nuestra; si el contador da 0 sobre el corpus,
    ''' la divergencia es demostrablemente inerte ahi (los FMRS de vanilla estan en rango) y solo puede
    ''' morder con mods. Medirlo asi evita una corrida A/B para una rama que quiza nunca se toma.</summary>
    Public ClampHits As Long = 0
    Public ReadOnly ClampSamples As New List(Of String)

    ''' <summary>The counter of values outside [-1, 1] the lerp used (diagnostic only: the engine does not clamp - no minss / maxss in
    ''' 0x1403FDC40 - and neither does FaceMorphBoneLaw.LerpDeRegion). History: the clamp the app had was removed on 2026-07-29 (it bit on
    ''' ClairHutchins 0x000226DC, 1,18 -&gt; 1); the counter stays as the instrument that says when this branch is exercised. The FO4 FaceTint
    ''' CLI prints it. Counted once per value per bone that uses it (the 3 positions, the 3 rotations, the scale three times).</summary>
    Private Sub AnotarFueraDeRango(v As Single())
        For i = 0 To 6
            Dim veces = If(i = 6, 3, 1)
            Dim x = v(i)
            If Single.IsNaN(x) OrElse Not (x > 1.0F OrElse x < -1.0F) Then Continue For
            For k = 1 To veces
                Threading.Interlocked.Increment(ClampHits)
                SyncLock ClampSamples
                    If ClampSamples.Count < 40 Then ClampSamples.Add($"{x:R} (fuera de rango, SIN clampear)")
                End SyncLock
            Next
        Next
    End Sub

    ''' <summary>Can this axis of a bone entry ever produce a non-zero delta?
    '''
    ''' Corollary of the engine's lerp (FaceMorphBoneLaw.LerpDeRegion, 0x1403FDC40): the only outputs
    ''' reachable are s·max and −(s·min), so the axis is dead iff BOTH endpoints are
    ''' zero — regardless of the region's Defaults.
    '''
    ''' Do NOT compare against the region Default. That was the old editor rule
    ''' (BoneRegionCard.RegionLiveComponents, que hasta la migración al Designer vivía en
    ''' EditFace_Form) and it contradicts the engine: with a non-zero
    ''' Default it would both hide live axes (min=max=0 but Default≠0 → reported live... and
    ''' worse, min≠0 with min=Default → reported dead while the engine still moves the bone).
    ''' Inert in vanilla only because all 32 regions across the 6 shipped JSONs have
    ''' Defaults = 0 on all 9 components; modded races can break that.</summary>
    Public Function IsFmrsAxisLive(minVal As Single, maxVal As Single) As Boolean
        Return minVal <> 0.0F OrElse maxVal <> 0.0F
    End Function

End Module
