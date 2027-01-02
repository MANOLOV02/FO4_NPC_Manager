Imports System.Text
Imports FO4_Base_Library
Imports FO4_Base_Library.Canon.CanonInterpretacion

''' <summary>
''' Head-part resolution helpers for NPC_Manager. App-specific (not promoted to
''' FO4_Base_Library) — only NPC_Manager merges NPC.PNAM with RACE.HeadParts;
''' Wardrobe_Manager has no NPC concept.
'''
''' Public Shared so multiple call sites inside NPC_Manager can share the same
''' implementation without duplication. Today's callers: MainForm render path +
''' FaceGenBuilder.
''' </summary>
Public Module HeadPartResolver

    ''' <summary>Reconstruction of RaceCompatibility's runtime FormList injection (see
    ''' <see cref="RaceCompatibilityCatalog"/>), consulted by <see cref="IsHdptValidForRace"/> so the head-part
    ''' CATALOGS (picker, LooksMenu preset gate) offer what the game's chargen menu would offer for a custom race.
    ''' Built once per load order in MainForm alongside the other RaceMenu catalogs; Nothing / empty ⇒ no-op.
    ''' NOT used by the render or the bake: the engine does not filter worn head parts by RNAM at all.</summary>
    Public Property RaceCompatCatalog As RaceCompatibilityCatalog

    ''' <summary>El mensaje de las guardas de <c>res</c>. Una sola redacción para las cinco, porque el
    ''' motivo es el mismo y estaba por escribirse cinco veces.</summary>
    Private Const SinSede As String =
        "Without ResolucionDeHeadParts there is no resolution: this module stopped accepting a " &
        "'pluginManager + Optional parseHdpt' precisely because the optional delegate silently resolved without " &
        "drafts. For a path without drafts, the way in is " &
        "ResolucionDeHeadParts.SinBorradores(plugins), which SAYS so." 

    ''' <summary>Merge NPC.PNAM head parts with RACE.HeadParts defaults per vanilla CK semantics.
    ''' Main types (1=Face, 2=Eyes, 3=Hair, 4=FacialHair, 5=Scar, 6=Eyebrows, 7=Meatcaps, 8=Teeth, 9=HeadRear):
    ''' NPC override wins; fall back to RACE default per type (gender-specific).
    ''' Type 0 Misc: should only appear as extras inside each main HDPT's HNAM; freestanding top-level
    ''' type=0 entries (rare/undocumented in vanilla) are preserved as additive to avoid data loss.
    ''' RACE.HeadParts per gender: Head Part\HEAD (con su propio INDX), declarado en la interfaz de cada
    ''' juego con su propia colección — RaceFO4.MaleHeadParts/FemaleHeadParts, RaceSSE.HeadParts/HeadParts2.
    ''' <para><b>Ola SSE S5 F5.4 (D-S5-6, decided 15-nov-2026 «Corregir todo, como el juego»): ONE list for the view, the FaceGen bake, the
    ''' preset and the pickers.</b> In Skyrim SE (the session's game, Canon.CanonBridge.SessionGame) this returns the ROOTS of
    ''' <see cref="SseEngineHeadParts"/> - the parts of the first level, of the NPC and of the race, in the list's order, with the law of the
    ''' unique types (a race scar enters next to the NPC's; an extra of a unique type already taken does not) - and
    ''' <see cref="EnumerateHdptChain"/> expands them into exactly that list. Fallout 4 keeps <see cref="MergeHeadPartsByType"/> (the law
    ''' above, today's: D-S5-6 is SkyrimSE.exe's law).</para></summary>
    ''' <param name="res">LA SEDE de resolución de head parts (<see cref="ResolucionDeHeadParts"/>), que
    ''' trae el orden de carga Y los borradores. ⛔ Es OBLIGATORIA y reemplazó al par
    ''' <c>pluginManager + Optional parseHdpt</c>: con el delegado opcional, un llamador que se olvidaba
    ''' de pasarlo resolvía sin borradores y el head part del usuario desaparecía sin un error. Además
    ''' el par permitía pasar un <c>pluginManager</c> y un parser cerrado sobre OTRO.</param>
    ''' <param name="parseRace">Parser de RACE cacheado, opcional. La RACE no es un head part: su caché
    ''' vive en <c>NpcRenderContext</c>, no en la sede de head parts.</param>
    Public Function MergeHeadPartsWithRaceDefaults(raceFormID As UInteger,
                                                   isFemale As Boolean,
                                                   npcHeadPartFormIDs As IReadOnlyList(Of UInteger),
                                                   res As ResolucionDeHeadParts,
                                                   Optional parseRace As Func(Of PluginRecord, Canon.IRace) = Nothing) As List(Of UInteger)
        If res Is Nothing Then Throw New ArgumentNullException(NameOf(res), SinSede)
        If SessionIsSkyrimSe() Then
            Return SseEngineHeadParts(raceFormID, isFemale, npcHeadPartFormIDs, res, parseRace).Where(Function(e) e.Parent = 0UI).Select(Function(e) e.FormID).ToList()
        End If
        Return MergeHeadPartsByType(raceFormID, isFemale, npcHeadPartFormIDs, res, parseRace)
    End Function

    ''' <summary>The law by type (Fallout 4's, and both games' before S5 F5.4): Canon.ResolverPartesDeCabeza over the sources [race, NPC] - see
    ''' MergeHeadPartsWithRaceDefaults' first paragraph. Called for Fallout 4 by MergeHeadPartsWithRaceDefaults and, with the Skyrim SE data, by
    ''' the membership control of CierreEnLoteNpcGate --mode headpart-list (the law of today, r2 rev-30).</summary>
    Public Function MergeHeadPartsByType(raceFormID As UInteger,
                                         isFemale As Boolean,
                                         npcHeadPartFormIDs As IReadOnlyList(Of UInteger),
                                         res As ResolucionDeHeadParts,
                                         Optional parseRace As Func(Of PluginRecord, Canon.IRace) = Nothing) As List(Of UInteger)
        If res Is Nothing Then Throw New ArgumentNullException(NameOf(res), SinSede)
        Dim safeNpcParts As IReadOnlyList(Of UInteger) = If(npcHeadPartFormIDs, CType(New List(Of UInteger)(), IReadOnlyList(Of UInteger)))
        If raceFormID = 0UI Then Return safeNpcParts.ToList()
        Dim raceRec = res.Plugins.GetRecord(raceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then
            Return safeNpcParts.ToList()
        End If
        Dim race = If(parseRace IsNot Nothing, parseRace(raceRec), Canon.CanonRecords.Race(raceRec, res.Plugins))
        ' La ley de "que head parts trae la raza para este genero" vive en UN solo lugar
        ' (CanonInterpretacion.HeadPartsDe): contempla los dos juegos y sus nombres propios. Aca estaba
        ' copiada a mano, asi que el dia que se corrija alla esta copia se queda vieja en silencio.
        Dim raceDefaults = Canon.CanonInterpretacion.HeadPartsDe(race, isFemale)

            Dim fuentes As New List(Of Canon.FuenteDePartes) From {
                New Canon.FuenteDePartes("raza", raceDefaults, False),
                New Canon.FuenteDePartes("npc", safeNpcParts, False)
            }
            ' La resolución va por la SEDE: así el render, el bake, el guardado y el picker ven lo mismo,
            ' incluidos los borradores. Antes esto era un lambda local que iba derecho al PluginManager.
            Return Canon.ResolverPartesDeCabeza(fuentes, AddressOf res.Hdpt)
    End Function

    ''' <summary>One entry of <see cref="SseEngineHeadParts"/>: the head part, the part whose HNAM brought it (0 = an NPC or race root), its
    ''' type as the law tests it (<c>[hdpt+0x6C]</c>, the record's PNAM: <c>TipoDeParte</c>), its EFFECTIVE type (the app's colour rule,
    ''' <see cref="ResolveEffectivePartType"/>: a Misc reached by an HNAM takes its parent's; S5 F5.4) and its position in the list.</summary>
    Public Structure SseEngineHeadPart
        Public FormID As UInteger
        Public Parent As UInteger
        Public Type As Integer
        Public EffectiveType As Integer
        Public Position As Integer
    End Structure

    ''' <summary>The session's game is Skyrim SE (Canon.CanonBridge.SessionGame: the game every record of the session is read with) - the
    ''' one test of which head-part law runs (S5 F5.4).</summary>
    Friend Function SessionIsSkyrimSe() As Boolean
        Return Canon.CanonBridge.SessionGame() = Canon.WbGame.Skyrim
    End Function

    ''' <summary>The head-part types the InitItem keeps once (<c>0x140390A50</c>: 1-4 and 6 - Face, Eyes, Hair, FacialHair, Eyebrows; Misc 0
    ''' and Scar 5 repeat).</summary>
    Private ReadOnly SseUniqueHeadPartTypes As New HashSet(Of Integer) From {1, 2, 3, 4, 6}

    ''' <summary>S5 F2.1 (A3, F0.1; verifier tanda 2 T2-1): THE NPC's head-part list as Skyrim SE's InitItem builds it - the one seat of a head
    ''' part's POSITION (ActorAssembly.HeadPart; r2 rev-30). TESNPC InitItem (vtable 0x14185EC20 slot 19, 0x1403C1570, 0x1403C1C4B..1CA8):
    ''' 0x1403C39C0 builds the list, 0x1403C5850 empties [npc+0x238] / [npc+0x240], 0x1403C5960 copies the list there in order; Load3D's face
    ''' without a FaceGen NIF (0x1403E7D10 -&gt; 0x140432B90, 0x140432BEF..C26) hangs the parts in that order.
    ''' <list type="number">
    ''' <item>The NPC's parts in order (0x1403CA2E0): each h is added unless it is already there (identity) or its type [h+0x6C] is already
    ''' marked and unique (0x140390A50); its type is marked (0x1403CA3EF..3FD) and its extra parts (BGSHeadPart +0x70 / count +0x80, loaded
    ''' by 0x140390280, 0x14039058A..5FD) follow in PREORDER with the same rule (0x1403CB8B0, recursive 0x1403CB9AB).</item>
    ''' <item>Then the race's parts for the sex ([race+0x4A8 + 8 sex]+0xC0, 0x1403C3A07..3A4F; the RACE's Head Data, CanonInterpretacion.HeadPartsDe):
    ''' each one whose type is missing or not unique, followed by its extras (0x1403C3B30..B39 -&gt; 0x1403CA1B0 -&gt; 0x1403CB8B0).</item>
    ''' </list>
    ''' A FormID that resolves to no head part (res.Hdpt Nothing) is not in the engine's arrays (a pointer it never had): skipped. The NPC's
    ''' parts are the caller's (the NPC's PNAM, or the template's when it takes the traits from one: the state the preview holds).
    ''' <para>THE common seat since S5 F5.4 (D-S5-6): MergeHeadPartsWithRaceDefaults returns its roots and EnumerateHdptChain its list, for the
    ''' view, the bake, the preset and the pickers. Its membership = the law of today's (MergeHeadPartsByType + HnamChainBreadthFirst) in the
    ''' 4,587 NPCs of the installed load order (F0.1b; CierreEnLoteNpcGate --mode headpart-list holds it).</para></summary>
    Public Function SseEngineHeadParts(raceFormID As UInteger,
                                       isFemale As Boolean,
                                       npcHeadPartFormIDs As IReadOnlyList(Of UInteger),
                                       res As ResolucionDeHeadParts,
                                       Optional parseRace As Func(Of PluginRecord, Canon.IRace) = Nothing) As List(Of SseEngineHeadPart)
        If res Is Nothing Then Throw New ArgumentNullException(NameOf(res), SinSede)
        Dim delNpc As IReadOnlyList(Of UInteger) = If(npcHeadPartFormIDs, CType(New List(Of UInteger)(), IReadOnlyList(Of UInteger)))
        Return SseInitItemList(delNpc, RaceHeadParts(raceFormID, isFemale, res, parseRace), res)
    End Function

    ''' <summary>THE walk of the InitItem (0x1403CA2E0 / 0x1403CB8B0; the race 0x1403C3A07..3A4F / 0x1403C3B30..B39; the unique types
    ''' 0x140390A50): <paramref name="npcParts"/> in order, each one unless already there (identity) or of a unique type already marked,
    ''' its type marked and its extras after it in preorder with the same rule; then <paramref name="raceParts"/> the same way (the race
    ''' loop's tests - already there, type missing or not unique - are the visit's). SseEngineHeadParts calls it with the NPC's and the race's
    ''' parts; EnumerateHdptChain with roots it already returned (no race): the roots of a list replay that list exactly, because a part the
    ''' visit rejects changes nothing. A FormID that resolves to no head part (res.Hdpt Nothing) is skipped. Then each entry's effective
    ''' type (AssignEffectiveTypes).</summary>
    Private Function SseInitItemList(npcParts As IEnumerable(Of UInteger), raceParts As IEnumerable(Of UInteger),
                                     res As ResolucionDeHeadParts) As List(Of SseEngineHeadPart)
        Dim salida As New List(Of SseEngineHeadPart)
        Dim vistos As New HashSet(Of UInteger)
        Dim tipos As New HashSet(Of Integer)
        Dim visitar As Action(Of UInteger, UInteger) = Nothing
        visitar = Sub(fid As UInteger, padre As UInteger)
                      If fid = 0UI Then Return
                      Dim h = res.Hdpt(fid)
                      If h Is Nothing Then Return
                      Dim t = h.TipoDeParte()
                      If vistos.Contains(fid) Then Return
                      Dim reglaDeTipo = True
#If DEBUG Then
                      ' CierreEnLoteNpcGate --mode headpart-list [headpart-list] directed mutants (S5 F5.4): an extra of a unique type already
                      ' taken enters (today's HNAM walk); a part added by hand (a draft of the sede) skips the rule of the types.
                      If padre <> 0UI AndAlso NpcGateMutant.Activo("hp-extra-unique-added") Then reglaDeTipo = False
                      If Borradores.EsFormIdDeBorrador(fid) AndAlso NpcGateMutant.Activo("hp-manual-bypass") Then reglaDeTipo = False
#End If
                      If reglaDeTipo AndAlso SseUniqueHeadPartTypes.Contains(t) AndAlso tipos.Contains(t) Then Return
                      vistos.Add(fid) : tipos.Add(t)
                      salida.Add(New SseEngineHeadPart With {.FormID = fid, .Parent = padre, .Type = t, .Position = salida.Count})
#If DEBUG Then
                      ' CierreEnLoteNpcGate --mode headpart-list directed mutant: the extras appended after every root, not in preorder.
                      If NpcGateMutant.Activo("headpart-extras-last") Then Return
#End If
                      For Each e In h.PartesExtra()
                          visitar(e, fid)
                      Next
                  End Sub
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode headpart-list directed mutant: the PNAM's order without the expansion (roots only, the race after).
        If NpcGateMutant.Activo("headpart-pnam-order") Then
            Dim soloRaices As New List(Of SseEngineHeadPart)
            For Each fid In npcParts.Concat(raceParts)
                If fid = 0UI OrElse res.Hdpt(fid) Is Nothing OrElse soloRaices.Any(Function(x) x.FormID = fid) Then Continue For
                soloRaices.Add(New SseEngineHeadPart With {.FormID = fid, .Type = res.Hdpt(fid).TipoDeParte(), .Position = soloRaices.Count})
            Next
            AssignEffectiveTypes(soloRaices, res)
            Return soloRaices
        End If
#End If
        For Each fid In npcParts
            visitar(fid, 0UI)
        Next
        For Each fid In raceParts
#If DEBUG Then
            ' CierreEnLoteNpcGate --mode headpart-list [headpart-list] directed mutant (S5 F5.4): today's rule for the race's scar - the NPC's
            ' type 5 slot wins entire (Canon.ResolverPartesDeCabeza), so the race's scar is dropped when the NPC has one.
            If NpcGateMutant.Activo("hp-race-scar-dropped") AndAlso tipos.Contains(5) AndAlso res.Hdpt(fid) IsNot Nothing AndAlso
               res.Hdpt(fid).TipoDeParte() = 5 Then Continue For
#End If
            visitar(fid, 0UI)
        Next
#If DEBUG Then
        If NpcGateMutant.Activo("headpart-extras-last") Then
            ' the extras of every listed part, after the roots, in the parts' order (the mutant's second half)
            Dim raices = salida.ToList()
            For Each r In raices
                Dim pila As New Stack(Of UInteger)
                Dim h = res.Hdpt(r.FormID)
                For Each e In h.PartesExtra().AsEnumerable().Reverse() : pila.Push(e) : Next
                While pila.Count > 0
                    Dim e = pila.Pop()
                    Dim he = res.Hdpt(e)
                    If e = 0UI OrElse he Is Nothing OrElse vistos.Contains(e) Then Continue While
                    Dim te = he.TipoDeParte()
                    If SseUniqueHeadPartTypes.Contains(te) AndAlso tipos.Contains(te) Then Continue While
                    vistos.Add(e) : tipos.Add(te)
                    salida.Add(New SseEngineHeadPart With {.FormID = e, .Parent = r.FormID, .Type = te, .Position = salida.Count})
                    For Each e2 In he.PartesExtra().AsEnumerable().Reverse() : pila.Push(e2) : Next
                End While
            Next
        End If
#End If
        AssignEffectiveTypes(salida, res)
        Return salida
    End Function

    ''' <summary>Each entry's effective type (the app's colour rule, the one of the Fallout 4 walk, ResolveEffectivePartType): a root's own
    ''' type, or a Misc root's promotion when another root lists it in its HNAM (BuildMiscToParentEffective over the list's roots); an
    ''' extra's own type, or for a Misc the type its parent hands down (the parent's effective type when it is not 0, else what the parent
    ''' itself inherited). The list is in preorder: a parent comes before its extras.</summary>
    Private Sub AssignEffectiveTypes(lista As List(Of SseEngineHeadPart), res As ResolucionDeHeadParts)
        Dim misc = BuildMiscToParentEffective(lista.Where(Function(e) e.Parent = 0UI).Select(Function(e) e.FormID).ToList(), res)
        Dim hereda As New Dictionary(Of UInteger, Integer)
        For i = 0 To lista.Count - 1
            Dim e = lista(i)
            Dim delPadre = -1
            If e.Parent <> 0UI AndAlso Not hereda.TryGetValue(e.Parent, delPadre) Then delPadre = -1
            e.EffectiveType = ResolveEffectivePartType(e.Type, delPadre, e.FormID, misc)
            lista(i) = e
            hereda(e.FormID) = If(e.EffectiveType <> 0, e.EffectiveType, delPadre)
        Next
    End Sub

    ''' <summary>S5 F5.4 (P-S5-7, decided 15-nov-2026 «orden del Creation Kit»): THE order in which the Skyrim SE FaceGen bake writes the shapes
    ''' of <paramref name="map"/> (BakeShapeMap): the head part's position in the list, DESCENDING - the CK writes the inverse of the expanded
    ''' list (3,562 / 3,579 FaceGeom of the archives, s5_propuesta F0.3) and the game hangs the NIF's children from the last to the first
    ''' (SkyrimSE.exe 0x1403C31BB..31C7, 0x1403C329F..32A8: firstAvail = 1 on an empty node appends), so it draws them in the list's order, as the view.
    ''' FaceGenBuilder's loop calls it in Skyrim SE (through BakeShapeOrder); Fallout 4 keeps its order by (type, EditorID).
    ''' CierreEnLoteNpcGate --mode bake-order runs it against the CK's NIFs without baking.</summary>
    Public Function SseBakeShapeOrder(map As IEnumerable(Of KeyValuePair(Of String, HdptChainEntry))) As List(Of KeyValuePair(Of String, HdptChainEntry))
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode bake-order [bake-order] directed mutant: the order of before S5 F5.4, by (type, EditorID).
        If NpcGateMutant.Activo("hp-bake-order-type") Then Return OrderByTypeAndEditorId(map)
#End If
        Return map.OrderByDescending(Function(p) p.Value.Position).ToList()
    End Function

    ''' <summary>S5 F5.4: THE order in which the FaceGen bake writes the shapes of <paramref name="map"/> (BakeShapeMap) - the one seat
    ''' FaceGenBuilder's loop and the CLI's --shapeorder call. Skyrim SE (the session's game, the same test as the list's law):
    ''' SseBakeShapeOrder (P-S5-7); Fallout 4: by (type, EditorID), as before (its order was neither measured nor decided in S5).</summary>
    Public Function BakeShapeOrder(map As IEnumerable(Of KeyValuePair(Of String, HdptChainEntry))) As List(Of KeyValuePair(Of String, HdptChainEntry))
        If SessionIsSkyrimSe() Then Return SseBakeShapeOrder(map)
        Return OrderByTypeAndEditorId(map)
    End Function

    ''' <summary>The bake's order by (the head part's type, its EditorID): Fallout 4's, and Skyrim SE's before S5 F5.4.</summary>
    Private Function OrderByTypeAndEditorId(map As IEnumerable(Of KeyValuePair(Of String, HdptChainEntry))) As List(Of KeyValuePair(Of String, HdptChainEntry))
        Return map.OrderBy(Function(p) p.Value.Hdpt.TipoDeParte()).ThenBy(Function(p) p.Key).ToList()
    End Function

    ''' <summary>THE map of what the FaceGen bake may write (FaceGenBuilder.BuildAllowedShapeMap, CierreEnLoteNpcGate --mode bake-order): the
    ''' list of the one seat (MergeHeadPartsWithRaceDefaults, then EnumerateHdptChain), by EditorID (case-insensitive; the first entry wins a
    ''' collision; a part without EditorID is not written).</summary>
    Public Function BakeShapeMap(raceFormID As UInteger, isFemale As Boolean, npcHeadPartFormIDs As IReadOnlyList(Of UInteger),
                                 res As ResolucionDeHeadParts) As Dictionary(Of String, HdptChainEntry)
        Dim allowed As New Dictionary(Of String, HdptChainEntry)(StringComparer.OrdinalIgnoreCase)
        For Each entry In BakeShapeChain(raceFormID, isFemale, npcHeadPartFormIDs, res)
            If String.IsNullOrEmpty(entry.Hdpt.EditorID) Then Continue For
            If Not allowed.ContainsKey(entry.Hdpt.EditorID) Then allowed(entry.Hdpt.EditorID) = entry
        Next
        Return allowed
    End Function

    ''' <summary>The walk behind <see cref="BakeShapeMap"/>, in its order (the roots of <see cref="MergeHeadPartsWithRaceDefaults"/> expanded by
    ''' <see cref="EnumerateHdptChain"/>), without dropping repeated EditorIDs: the one seat of the bake's head part list. pre-S7 paso 12e: the
    ''' FaceGen bake reads from it the hair whose cloth the CK instances in the scene of model A (FaceGenBuildPipeline.PeloDelModeloA).</summary>
    Public Function BakeShapeChain(raceFormID As UInteger, isFemale As Boolean, npcHeadPartFormIDs As IReadOnlyList(Of UInteger),
                                   res As ResolucionDeHeadParts) As IEnumerable(Of HdptChainEntry)
        Return EnumerateHdptChain(MergeHeadPartsWithRaceDefaults(raceFormID, isFemale, npcHeadPartFormIDs, res), res)
    End Function

    ''' <summary>S5 F5.4 (P-S5-8, decided 15-nov-2026 «como RaceMenu»): THE head parts a preset takes from an NPC's state
    ''' (MainForm.BuildPresetFromState: the .jslot of Skyrim SE, Copy / Paste Look), each with its position. Skyrim SE = skee64's SavePreset
    ''' (PresetInterface.cpp:343-366, :410-417): npc-&gt;headparts in index order - the InitItem's expanded list, SseEngineHeadParts - without
    ''' the parts flagged Is Extra Part (DATA 0x08, GameForms.h:792 / :806), and `type` = the index in that array (partList.emplace(i, ...),
    ''' :364 / :414): the Position here, with the extras counted. Fallout 4 (LooksMenu, unchanged): the roots by type (MergeHeadPartsByType)
    ''' without the 0x08, Position -1.</summary>
    Public Function PresetHeadParts(raceFormID As UInteger, isFemale As Boolean, npcHeadPartFormIDs As IReadOnlyList(Of UInteger),
                                    res As ResolucionDeHeadParts,
                                    Optional parseRace As Func(Of PluginRecord, Canon.IRace) = Nothing) As List(Of (FormID As UInteger, Position As Integer))
        If res Is Nothing Then Throw New ArgumentNullException(NameOf(res), SinSede)
        Dim r As New List(Of (FormID As UInteger, Position As Integer))
        Dim sinFiltro = False
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode preset-list [preset-list] directed mutant: the 0x08 filter dropped.
        sinFiltro = NpcGateMutant.Activo("preset-keeps-extras")
#End If
        Dim lista As IEnumerable(Of (FormID As UInteger, Position As Integer))
        If SessionIsSkyrimSe() Then
            lista = SseEngineHeadParts(raceFormID, isFemale, npcHeadPartFormIDs, res, parseRace).Select(Function(e) (e.FormID, e.Position))
#If DEBUG Then
            ' CierreEnLoteNpcGate --mode preset-list [preset-list] directed mutant: the list of before S5 F5.4 (the roots by type).
            If NpcGateMutant.Activo("preset-merged-order") Then
                lista = MergeHeadPartsByType(raceFormID, isFemale, npcHeadPartFormIDs, res, parseRace).Select(Function(f, i) (f, i))
            End If
#End If
        Else
            lista = MergeHeadPartsByType(raceFormID, isFemale, npcHeadPartFormIDs, res, parseRace).Select(Function(f) (f, -1))
        End If
        For Each e In lista
            If e.FormID = 0UI Then Continue For
            ' ⛔ Por la SEDE, sin guarda previa (MainForm.BuildPresetFromState): un head part BORRADOR resuelve aca.
            Dim hd = res.Hdpt(e.FormID)
            If hd Is Nothing Then Continue For
            If hd.FlagsIsExtraPart AndAlso Not sinFiltro Then Continue For
            r.Add(e)
        Next
        Return r
    End Function

    ''' <summary>The race's head parts for the sex, in the RACE's order (the one rule, CanonInterpretacion.HeadPartsDe); none without a race.</summary>
    Private Function RaceHeadParts(raceFormID As UInteger, isFemale As Boolean, res As ResolucionDeHeadParts,
                                   parseRace As Func(Of PluginRecord, Canon.IRace)) As List(Of UInteger)
        If raceFormID = 0UI Then Return New List(Of UInteger)
        Dim raceRec = res.Plugins.GetRecord(raceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return New List(Of UInteger)
        Dim race = If(parseRace IsNot Nothing, parseRace(raceRec), Canon.CanonRecords.Race(raceRec, res.Plugins))
        Return Canon.CanonInterpretacion.HeadPartsDe(race, isFemale)
    End Function

    ''' <summary>Si <paramref name="hdptFormID"/> es valido para un NPC de <paramref name="raceFormID"/>. Pasa
    ''' cuando: (a) HDPT.RNAM = 0 y la RACE destino declara head parts, o sea que es humanoide; (b) el RNAM
    ''' apunta a una FLST que contiene la raza; o (c) la RACE nombra al HDPT como default de genero.
    ''' <para>El camino (a) exige que la RACE tenga head parts porque RNAM=0 no es un pase universal: hay NPCs no
    ''' humanoides (perros) cuyo PNAM lista head parts humanas con RNAM=0 que el motor no dibuja, justamente
    ''' porque su raza declara cero head parts.</para>
    ''' <para><paramref name="raceHasAnyHeadParts"/> lo provee el caller.</para>
    ''' <para>⛔ Acá vivía un parámetro <c>flstCache As Dictionary(...)</c> que el caller tenía que
    ''' compartir entre llamadas, y <b>memoizaba el FRACASO</b>: <c>flstCache(hdpt.ValidRaces) = flst</c>
    ''' se ejecutaba también cuando la FLST no resolvía. Con un <c>RNAM</c> apuntando a una FLST
    ''' BORRADOR eso guardaba <c>Nothing</c>, el head part se filtraba, y <b>seguía filtrándose aunque
    ''' el usuario guardara la FLST</b>, porque esa caché no se invalidaba nunca. La caché se mudó
    ''' adentro de <see cref="ResolucionDeHeadParts"/>, donde el borrador se consulta ANTES y donde hay
    ''' una invalidación con dueño.</para></summary>
    Public Function IsHdptValidForRace(hdptFormID As UInteger,
                                       raceFormID As UInteger,
                                       isFemale As Boolean,
                                       res As ResolucionDeHeadParts,
                                       Optional raceDefaults As HashSet(Of UInteger) = Nothing,
                                       Optional raceHasAnyHeadParts As Boolean = True) As Boolean
        If res Is Nothing Then Throw New ArgumentNullException(NameOf(res), SinSede)
        If hdptFormID = 0UI Then Return False
        Dim hdpt = res.Hdpt(hdptFormID)
        If hdpt Is Nothing Then Return False
        Return IsHdptValidForRace(hdpt, hdptFormID, raceFormID, isFemale, res, raceDefaults, raceHasAnyHeadParts)
    End Function

    ''' <summary>La MISMA ley, para quien YA TIENE la vista del record en la mano.
    ''' <para>⛔ Existe porque preguntar por FormID obliga a que el record esté RESUELTO, y el editor de
    ''' head parts tiene casos donde no lo está: un «New (blank)» no se registra hasta que el usuario
    ''' escribe algo —a propósito, para no dejar borradores basura—, así que la sede devolvía Nothing y el
    ''' panel de validez informaba «RNAM includes race ....... NO» sobre un record cuyo RNAM es 0, que
    ''' PASA. Con la vista en la mano no hay resolución que pueda fallar.</para>
    ''' <para>El FormID sigue haciendo falta: el camino (c) pregunta si la RACE lo declara como default
    ''' de género, y eso se contesta por identidad, no por contenido.</para></summary>
    Public Function IsHdptValidForRace(hdpt As Canon.IHdpt,
                                       hdptFormID As UInteger,
                                       raceFormID As UInteger,
                                       isFemale As Boolean,
                                       res As ResolucionDeHeadParts,
                                       Optional raceDefaults As HashSet(Of UInteger) = Nothing,
                                       Optional raceHasAnyHeadParts As Boolean = True) As Boolean
        If res Is Nothing Then Throw New ArgumentNullException(NameOf(res), SinSede)
        If hdpt Is Nothing Then Return False

        ' Path (a): no race restriction declared. Pass only if the RACE itself uses head parts
        ' (humanoid). Non-humanoid races (dog/robot/creature) drop RNAM=0 HDPTs even though
        ' a buggy NPC.PNAM might list one — engine-faithful behavior.
        If hdpt.ValidRaces = 0UI Then Return raceHasAnyHeadParts

        ' Path (b): RNAM points to a FLST and the FLST contains the target race. La FLST la resuelve la
        ' SEDE (borrador primero, caché adentro): ver el ⛔ del sumario sobre el fracaso memoizado.
        Dim flst As Canon.IFlst = res.Flst(hdpt.ValidRaces)
        If flst IsNot Nothing AndAlso flst.Miembros().Contains(raceFormID) Then Return True

        ' Path (b'): the FormList as the GAME would have it. RaceCompatibility's proxyRaces script INSERTS a mod's
        ' custom races into the vanilla head-part FormLists at runtime (once, on OnInit) — nothing of that is ever
        ' written to a plugin, so the record says "not a member" while the game's own chargen menu says it is. The
        ' catalog reconstructs that insertion from the QUST's VMAD + the mod's compiled script. Without it every
        ' custom-race NPC (COtR & co) would be offered ONLY its own mod's head parts and not a single vanilla hair.
        ' Empty catalog (no such mod installed, or FO4) ⇒ this is a no-op and the filter behaves exactly as before.
        If RaceCompatCatalog IsNot Nothing AndAlso RaceCompatCatalog.ContainsRace(hdpt.ValidRaces, raceFormID) Then Return True

        ' Path (c): the NPC's RACE record declares this HDPT as a gender-default.
        If raceDefaults IsNot Nothing AndAlso raceDefaults.Contains(hdptFormID) Then Return True

        Return False
    End Function

    ''' <summary>Si un preset de LooksMenu es compatible con la raza del NPC destino. La compatibilidad la
    ''' deciden SOLO las head parts: todas tienen que pasar <see cref="IsHdptValidForRace"/> (conjunto vacio =
    ''' compatible).
    ''' <para>Las capas de FaceTint NO gatean: un tint cuyo Index no resuelve contra esta raza no es motivo para
    ''' ocultar el preset entero. Se conserva verbatim en el NPC (round-trippea al guardar) pero queda inerte, el
    ''' compositor lo saltea y el editor esconde su fila. Las head parts si gatean porque un HDPT de otra raza
    ''' cambiaria una malla entera (pelo, ojos), que es el apply parcial que el usuario si quiere ocultar.</para>
    ''' <para><paramref name="ignoreFaceBaseHeadPart"/> (camino SSE): saltea la head part base de cara. Los
    ''' presets .jslot de RaceMenu traen la cabeza base especifica de la raza del autor, que legitimamente falla
    ''' contra otra raza, pero skee aplica el sculpt sobre la cabeza base de la raza propia: si eso descartara el
    ''' preset, casi todos los cross-race desaparecerian del browser. Pelo, ojos y cejas siguen gateando; FO4 lo
    ''' deja en False.</para></summary>
    Public Function IsPresetCompatibleWithRace(preset As LooksmenuLoader.LooksmenuPreset,
                                               raceFormID As UInteger,
                                               isFemale As Boolean,
                                               res As ResolucionDeHeadParts,
                                               race As Canon.IRace,
                                               raceDefaults As HashSet(Of UInteger),
                                               Optional ignoreFaceBaseHeadPart As Boolean = False) As Boolean
        If res Is Nothing Then Throw New ArgumentNullException(NameOf(res), SinSede)
        If preset Is Nothing Then Return False

        ' Diagnostic: when the logger is on, record the concrete reason a preset is judged
        ' race-incompatible (which HDPT). Gated + lazy so it's a no-op with logging off.
        ' presetName is captured once for the lambdas below.
        Dim presetName As String = IO.Path.GetFileName(preset.SourcePath)

        ' HeadPart compatibility — every declared HDPT must be valid for the target race.
        ' (Tints are deliberately NOT checked here — see the summary above.)
        ' "Declared" = lo que el ARCHIVO trae: las aplicadas (HeadPartFormIDs) MÁS las que el mapper SSE resolvió
        ' pero el motor no aplicaría a este actor (SseHeadPartsFiltradasPorMotor, skee64 PresetInterface.cpp:164-175).
        ' Sin la segunda lista, un .jslot de otra raza pasaría este gate justo porque el motor le descarta el pelo:
        ' el browser lo listaría como compatible y el usuario lo cargaría para verlo aplicar nada.
        Dim declaradas As IEnumerable(Of UInteger) = If(preset.HeadPartFormIDs, Enumerable.Empty(Of UInteger)())
        If preset.SseHeadPartsFiltradasPorMotor IsNot Nothing AndAlso preset.SseHeadPartsFiltradasPorMotor.Count > 0 Then
            declaradas = declaradas.Concat(preset.SseHeadPartsFiltradasPorMotor)
        End If
        If declaradas IsNot Nothing Then
            For Each fid In declaradas
                If fid = 0UI Then Continue For
                ' SSE: don't let the race-specific base HEAD (Face, PartType=1) gate the preset.
                If ignoreFaceBaseHeadPart Then
                    Dim hd = res.Hdpt(fid)
                    If hd IsNot Nothing Then
                        If hd.TipoDeParte() = 1 Then
                            Dim fidFace = fid
                            Logger.LogLazy(Function() $"[LMLoad] '{presetName}': skipping base-head (Face) HDPT 0x{fidFace:X8} from race-compat gate (SSE — skee applies the preset sculpt over the NPC's own base head).")
                            Continue For
                        End If
                    End If
                End If
                If Not IsHdptValidForRace(fid, raceFormID, isFemale, res, raceDefaults) Then
                    Dim fidLocal = fid
                    Logger.LogLazy(Function() $"[LMLoad] DROP '{presetName}' as race-incompatible: HDPT 0x{fidLocal:X8} not valid for race 0x{raceFormID:X8} (gender={If(isFemale, "F", "M")}). HDPT's RACE/FLST does not list this race and it is not a race gender-default.")
                    Return False
                End If
            Next
        End If

        Logger.LogLazy(Function() $"[LMLoad] KEEP '{presetName}' as race-compatible for race 0x{raceFormID:X8} (gender={If(isFemale, "F", "M")}). (HeadParts OK; unresolved tint layers, if any, are preserved verbatim but not applied/editable.)")
        Return True
    End Function

    ''' <summary>Precompute the Misc(0) -> parent-effective-type promotion over a set of root
    ''' HDPTs: if a root HDPT is declared as a Misc(0) HNAM extra of another root whose type is
    ''' non-zero, it inherits that parent's type even when visited at top level. Order-independent.
    ''' Single source of truth shared by the render candidate walk (MainForm.CollectHeadPartCandidates)
    ''' and <see cref="EnumerateHdptChain"/>.</summary>
    Public Function BuildMiscToParentEffective(rootFormIDs As IEnumerable(Of UInteger),
                                               res As ResolucionDeHeadParts) As Dictionary(Of UInteger, Integer)
        Dim result As New Dictionary(Of UInteger, Integer)
        If res Is Nothing Then Throw New ArgumentNullException(NameOf(res), SinSede)
        If rootFormIDs Is Nothing Then Return result
        Dim parsed As New Dictionary(Of UInteger, Canon.IHdpt)
        For Each fid In rootFormIDs
            If fid = 0UI OrElse parsed.ContainsKey(fid) Then Continue For
            Dim hd = res.Hdpt(fid)
            If hd IsNot Nothing Then parsed(fid) = hd
        Next
        For Each parentKv In parsed
            Dim parentEff = parentKv.Value.TipoDeParte()
            If parentEff = 0 Then Continue For
            If parentKv.Value.PartesExtra() Is Nothing Then Continue For
            For Each extraFid In parentKv.Value.PartesExtra()
                Dim extraData As Canon.IHdpt = Nothing
                If Not parsed.TryGetValue(extraFid, extraData) Then Continue For
                If extraData.TipoDeParte() <> 0 Then Continue For
                If Not result.ContainsKey(extraFid) Then result(extraFid) = parentEff
            Next
        Next
        Return result
    End Function

    ''' <summary>Per-node effective-type rule: the HDPT's own PartType, unless it is Misc(0) — then
    ''' inherit the parent's effective type (HNAM cascade, <paramref name="parentPartType"/> &gt;= 0),
    ''' or the precomputed top-level promotion (<paramref name="parentPartType"/> &lt; 0). Single
    ''' source of truth shared by the render walk and <see cref="EnumerateHdptChain"/>.</summary>
    Public Function ResolveEffectivePartType(ownPartType As Integer,
                                             parentPartType As Integer,
                                             hdptFormID As UInteger,
                                             miscToParentEffective As Dictionary(Of UInteger, Integer)) As Integer
        If ownPartType <> 0 Then Return ownPartType
        If parentPartType >= 0 Then Return parentPartType
        If miscToParentEffective IsNot Nothing Then
            Dim promoted As Integer = 0
            If miscToParentEffective.TryGetValue(hdptFormID, promoted) Then Return promoted
        End If
        Return ownPartType
    End Function

    ''' <summary>Borra en cascada los hijos Misc(0) standalone que quedaron HUERFANOS al remover o reemplazar una
    ''' head part. Un Misc que vivia en el HNAM del padre removido queda huerfano: su tipo efectivo colapsa a
    ''' Misc(0), no le aplica paleta de pelo ni de barba, y se dibuja con el color por defecto del BGSM. Se
    ''' descartan, EXCEPTO los que todavia reclame otro padre presente (incluido un padre de reemplazo que
    ''' comparta el extra, asi que un hairline declarado por el pelo viejo y el nuevo sobrevive). Los extras que
    ''' no son Misc, y los Misc que nunca estuvieron en el HNAM del padre removido (addons independientes como la
    ''' sombra de boca o el AO/wet), no se tocan.
    ''' <para>Fuente unica de dos callers, para que un cambio de pelo por preset descarte el hairline viejo
    ''' EXACTAMENTE igual que el editor manual. El caller del saver DEBE gatear en "el preset realmente reemplazo
    ''' al padre de ese PartType": pasar un padre sin cambios no haria nada, pero el gate evita siquiera
    ''' considerar un extra cuyo padre quedo intacto.</para>
    ''' <para><paramref name="resolveHdpt"/> mapea FormID a su <see cref="Canon.IHdpt"/> parseado; cada caller pasa
    ''' su propia cache.</para></summary>
    Public Sub CascadeRemoveOrphanedHnamMisc(headParts As List(Of UInteger),
                                             removedParentFid As UInteger,
                                             resolveHdpt As Func(Of UInteger, Canon.IHdpt))
        If headParts Is Nothing OrElse resolveHdpt Is Nothing Then Return
        Dim removedHdpt = resolveHdpt(removedParentFid)
        If removedHdpt Is Nothing Then Return
        If removedHdpt.TipoDeParte() = 0 Then Return   ' a Misc has no HNAM children to orphan
        If removedHdpt.PartesExtra() Is Nothing OrElse removedHdpt.PartesExtra().Count = 0 Then Return

        Dim extras As New HashSet(Of UInteger)(removedHdpt.PartesExtra())
        ' If another head part still in the list declares one of these extras in its HNAM, it's a live
        ' HNAM child of that parent — keep it (covers a hairline shared by the old and new hair).
        Dim claimedByOtherParent As New HashSet(Of UInteger)
        For Each otherFid In headParts
            If otherFid = removedParentFid Then Continue For
            Dim otherHdpt = resolveHdpt(otherFid)
            If otherHdpt Is Nothing OrElse otherHdpt.PartesExtra() Is Nothing Then Continue For
            For Each ex In otherHdpt.PartesExtra()
                If extras.Contains(ex) Then claimedByOtherParent.Add(ex)
            Next
        Next
        For i = headParts.Count - 1 To 0 Step -1
            Dim fid = headParts(i)
            If Not extras.Contains(fid) Then Continue For
            If claimedByOtherParent.Contains(fid) Then Continue For
            Dim extraHdpt = resolveHdpt(fid)
            If extraHdpt Is Nothing OrElse extraHdpt.TipoDeParte() <> 0 Then Continue For
            headParts.RemoveAt(i)
        Next
    End Sub

    ''' <summary>Dadas las head parts crudas del NPC.PNAM y las de un preset, devuelve los FormID de Misc
    ''' standalone que quedan HUERFANOS porque el preset reemplazo a su padre: es el conjunto que un apply (Load
    ''' LooksMenu/RaceMenu, Copy/Paste) tiene que registrar en
    ''' <see cref="LooksmenuLoader.LooksmenuPreset.SuppressedRawHeadPartFormIDs"/> para que la union cruda del
    ''' guardado los descarte, igual que hace Edit Face en un cambio manual de pelo.
    ''' <para>Mergea crudo y preset igual que persiste el saver (un HDPT por tipo principal, gana el preset; los
    ''' Misc se acumulan) y, por cada padre de tipo principal que el preset REEMPLAZO por otro HDPT, junta los
    ''' hijos Misc huerfanos de ese padre crudo via <see cref="CascadeRemoveOrphanedHnamMisc"/>. Asi el guardado
    ''' coincide con el render, que ya rearma las head parts como defaults de raza + preset.</para>
    ''' <para>No es la regresion de las pestanas: aquella venia de filtrar los extras crudos SIN CONDICION,
    ''' mientras que esto solo se dispara ante un reemplazo real y la cascada conserva todo extra que siga
    ''' reclamando un padre vivo.</para></summary>
    Public Function ComputeReplacedParentOrphanMisc(rawParts As IEnumerable(Of UInteger),
                                                    presetParts As IEnumerable(Of UInteger),
                                                    resolveHdpt As Func(Of UInteger, Canon.IHdpt)) As HashSet(Of UInteger)
        Dim result As New HashSet(Of UInteger)
        If rawParts Is Nothing OrElse presetParts Is Nothing OrElse resolveHdpt Is Nothing Then Return result

            Dim fuentes As New List(Of Canon.FuenteDePartes) From {
                New Canon.FuenteDePartes("crudo", rawParts.ToList(), False),
                New Canon.FuenteDePartes("preset", presetParts.ToList(), False)
            }
            Dim finalFlat = Canon.ResolverPartesDeCabeza(fuentes, resolveHdpt)
            Dim sobrevive As New HashSet(Of UInteger)(finalFlat)

            For Each fid In rawParts
                If fid = 0UI Then Continue For
                Dim hdRaw = resolveHdpt(fid)
                If hdRaw Is Nothing Then Continue For
                If hdRaw.ClasificarHeadPart(False).Clase <> Canon.ClaseDeHeadPart.Slot Then Continue For
                If sobrevive.Contains(fid) Then Continue For
                Dim before As New HashSet(Of UInteger)(finalFlat)
                CascadeRemoveOrphanedHnamMisc(finalFlat, fid, resolveHdpt)
                before.ExceptWith(finalFlat)
                result.UnionWith(before)
            Next
            Return result
    End Function

    ''' <summary>LOS CUATRO FILTROS DEL SELECTOR, en un solo lugar y devueltos por separado.
    '''
    ''' <para>⛔⛔ Estaban escritos TRES veces: la vuelta del orden de carga y la de los borradores
    ''' en <c>HeadPartPicker_Form.BuildCandidates</c>, y una tercera en el panel de validez del
    ''' editor de head parts. Y las tres NO decían lo mismo: el panel no contaba el filtro del TIPO
    ''' y aplicaba el de «es un extra» SIN la excepción de Misc, así que podía prometer que un
    ''' record iba a aparecer en un selector que lo filtraba, y al revés. El usuario no tiene forma
    ''' de saber cuál de las tres le está hablando.</para>
    '''
    ''' <para>⛔ DEVUELVE LOS CUATRO, no un «sirve / no sirve». El panel existe para decir CUÁL falla
    ''' — pinta una línea por filtro —, así que colapsarlos en un booleano obligaría al panel a
    ''' recalcular por su cuenta y volvería la divergencia por la puerta de al lado. El selector, que
    ''' sólo necesita el «Y», usa <see cref="FiltrosDePicker.Pasa"/>.</para>
    '''
    ''' <para>⛔ EL FILTRO DE «ES UN EXTRA» NO APLICA A MISC, y eso no es una excepción cómoda: Misc
    ''' es exactamente donde viven los HDPT de tipo agregado en vanilla (pestañas, AO, wet, hairlines,
    ''' sombra de boca), y el usuario que abrió «+Misc» pidió esa lista. Para los tipos con slot, el
    ''' usuario elige el PADRE y el motor arrastra sus <c>HNAM</c>.</para></summary>
    Public Structure FiltrosDePicker
        ''' <summary><c>HDPT.PartType</c> coincide con el tipo pedido.</summary>
        Public TipoOk As Boolean
        ''' <summary>No es un extra <c>HNAM</c>. Siempre True para el tipo 0 (Misc).</summary>
        Public NoEsExtraOk As Boolean
        ''' <summary>Declara el bit del género pedido, o no declara ninguno (universal).</summary>
        Public GeneroOk As Boolean
        ''' <summary>La raza le entra por <c>RNAM</c> o por los defaults de la RACE.</summary>
        Public RazaOk As Boolean
        ''' <summary>Los cuatro. Es lo que usa el selector.</summary>
        Public ReadOnly Property Pasa As Boolean
            Get
                Return TipoOk AndAlso NoEsExtraOk AndAlso GeneroOk AndAlso RazaOk
            End Get
        End Property
    End Structure

    ' ⛔⛔ ACÁ HABÍA TRES CONSTANTES CON LOS BITS DE `DATA` — `BitMacho`, `BitHembra`,
    ' `BitEsExtra` — y el comentario decía «escritos una vez». Era falso y lo escribí yo: saqué la
    ' copia que vivía en el formulario del selector y CREÉ OTRA acá, mientras una tercera seguía
    ' viva en `MainForm`. Tres deletreos del mismo bit.
    '   Y sobraban las tres: **el esquema los declara con nombre** — `FlagsMale`, `FlagsFemale`,
    ' `FlagsIsExtraPart` en la interfaz generada, con su doc «Bit 3 de DATA\Flags: Is Extra Part» —
    ' y todo el resto del árbol los usa así. Una tabla a mano que repite lo que el formato declara
    ' es duplicación CON EL ESQUEMA, que es la peor de las tres: el día que el esquema cambie, la
    ' copia sigue contestando el valor viejo y nadie se entera.

    ''' <summary>Los cuatro filtros para un head part concreto. <paramref name="tipoPedido"/> es el
    ''' slot que el usuario abrió (0 = el balde Misc).</summary>
    ''' <param name="hdptFormID">La identidad con la que preguntar por la raza. Va aparte de
    ''' <paramref name="hdpt"/> porque un borrador nuevo tiene el encabezado del record en CERO y la
    ''' sede lo indexa por el FormID del borrador.</param>
    Public Function FiltrarParaPicker(hdpt As Canon.IHdpt, hdptFormID As UInteger,
                                      tipoPedido As Integer, raceFormID As UInteger,
                                      isFemale As Boolean, res As ResolucionDeHeadParts,
                                      Optional raceDefaults As HashSet(Of UInteger) = Nothing) As FiltrosDePicker
        Dim f As New FiltrosDePicker()
        If hdpt Is Nothing Then Return f
        f.TipoOk = (hdpt.TipoDeParte() = tipoPedido)
        f.NoEsExtraOk = (tipoPedido = 0) OrElse Not hdpt.FlagsIsExtraPart
        Dim hayMacho = hdpt.FlagsMale
        Dim hayHembra = hdpt.FlagsFemale
        ' Sin ningún bit se trata como universal: hay mods que los dejan los dos en cero.
        f.GeneroOk = (Not hayMacho AndAlso Not hayHembra) OrElse If(isFemale, hayHembra, hayMacho)
        f.RazaOk = IsHdptValidForRace(hdpt, hdptFormID, raceFormID, isFemale, res, raceDefaults)
        Return f
    End Function

    ''' <summary>One yielded entry of <see cref="EnumerateHdptChain"/>: the parsed HDPT plus the
    ''' EFFECTIVE part type. Effective type = the HDPT's own PartType, except a Misc(0) sub-part
    ''' reached through a parent's HNAM inherits the parent's type (a hair Hairline, HDPT
    ''' PartType=Misc, becomes effective type Hair=3). This is the single source of truth for the
    ''' rule the render applies inline in <c>MainForm.CollectHeadPartCandidate</c>; callers that
    ''' need to color/treat a sub-part like its parent (e.g. hair palette on a hairline) must use
    ''' <see cref="EffectivePartType"/>, not <c>Hdpt.PartType</c>.</summary>
    Public Class HdptChainEntry
        Public Property Hdpt As Canon.IHdpt
        Public Property EffectivePartType As Integer
        ''' <summary>El FormID que el recorrido CAMINO para llegar a este nodo.
        ''' <para>⛔⛔ NO usar <c>Hdpt.FormID</c> para identificar la entrada: el FormID del ENCABEZADO de
        ''' un borrador NUEVO es <b>CERO</b>. Es el contrato compartido por las SIETE clases de borrador
        ''' —<c>Draft.FormID</c> es la identidad y el writer estampa el real al emitir—, no una
        ''' particularidad de HDPT.</para>
        ''' <para>⛔ EL DOC DECÍA «hoy ningún consumidor de la app lo lee» Y ERA FALSO. El censo: el
        ''' horneado indexa por <c>EditorID</c> y el de morphs por clave de malla, pero
        ''' <c>FO4_FaceTint_CLI</c> identificaba cada entrada por el FormID del encabezado, y tres
        ''' arneses también (<c>HairlineDupProbe</c> ×2, su <c>SelfTest</c>, <c>HairTintGateProbe</c>).
        ''' Los cinco pasaron a <c>Fid</c>. La divergencia era LATENTE — ninguno de esos caminos ve
        ''' borradores de sesión —, pero «nadie lo lee» era una afirmación sin censo. El primer intento de <c>Tools\HdptBorradorRenderGate</c> se la comió y
        ''' reportó «la cadena no recorre el borrador» cuando sí lo recorría, con FormID 0.</para></summary>
        Public Property Fid As UInteger
        ''' <summary>S5 F5.4: the part whose HNAM brought this entry (0 = a root).</summary>
        Public Property Parent As UInteger
        ''' <summary>S5 F5.4: the entry's position in Skyrim SE's list (SseEngineHeadParts, the InitItem's: the order the game hangs and the
        ''' bake writes, SseBakeShapeOrder); -1 in Fallout 4's walk (HnamChainBreadthFirst), which has no position.</summary>
        Public Property Position As Integer = -1
    End Class

    ''' <summary>Expansion BFS de una cadena de HDPT por <c>ExtraPartFormIDs</c> (extras HNAM). Devuelve cada
    ''' HDPT alcanzable (con su tipo efectivo) desde <paramref name="rootFormIDs"/>, incluidos los propios roots.
    ''' Los ciclos se cortan con un visited-set y los records que no son HDPT o no parsean se saltean.
    ''' <para>Los HDPT vanilla usan HNAM para colgar sub-partes tecnicas (pestanas, AO/wet, hairlines, sombra de
    ''' boca, dientes), asi que cualquier cosa que quiera "dibujar el mismo conjunto de shapes que el motor"
    ''' necesita esta expansion: la malla del padre sola esta incompleta.</para>
    ''' <para>Regla de tipo efectivo (espeja el recorrido del render): un sub-part Misc(0) hereda el tipo efectivo
    ''' del padre que lo alcanzo por HNAM, y un Misc de primer nivel que ADEMAS es extra HNAM de otro root se
    ''' promueve al tipo de ese padre, asi que el resultado no depende del orden.</para>
    ''' <para><b>S5 F5.4 (D-S5-6):</b> in Skyrim SE (the session's game) the walk is the InitItem's (SseInitItemList over the roots, in their
    ''' order): the extras in PREORDER, an extra of a unique type already taken left out with its own extras, each entry with its Parent and
    ''' its Position; with the roots of MergeHeadPartsWithRaceDefaults it yields exactly SseEngineHeadParts. Fallout 4 keeps this breadth
    ''' walk (HnamChainBreadthFirst).</para></summary>
    Public Iterator Function EnumerateHdptChain(rootFormIDs As IEnumerable(Of UInteger),
                                                res As ResolucionDeHeadParts) As IEnumerable(Of HdptChainEntry)
        If res Is Nothing Then Throw New ArgumentNullException(NameOf(res), SinSede)
        If rootFormIDs Is Nothing Then Return
        If SessionIsSkyrimSe() Then
            For Each e In SseInitItemList(rootFormIDs.ToList(), Enumerable.Empty(Of UInteger)(), res)
                Yield New HdptChainEntry With {.Hdpt = res.Hdpt(e.FormID), .EffectivePartType = e.EffectiveType, .Fid = e.FormID,
                                               .Parent = e.Parent, .Position = e.Position}
            Next
            Return
        End If
        For Each e In HnamChainBreadthFirst(rootFormIDs, res)
            Yield e
        Next
    End Function

    ''' <summary>The HNAM walk by breadth (Fallout 4's, and both games' before S5 F5.4): the roots, then their extras level by level, a part
    ''' once; the effective type by the shared rule. Called by EnumerateHdptChain in Fallout 4 and, with the Skyrim SE data, by the membership
    ''' control of CierreEnLoteNpcGate --mode headpart-list (the law of today, r2 rev-30).</summary>
    Public Iterator Function HnamChainBreadthFirst(rootFormIDs As IEnumerable(Of UInteger),
                                                   res As ResolucionDeHeadParts) As IEnumerable(Of HdptChainEntry)
        If res Is Nothing Then Throw New ArgumentNullException(NameOf(res), SinSede)
        If rootFormIDs Is Nothing Then Return
        Dim roots = rootFormIDs.Where(Function(f) f <> 0UI).ToList()

        ' Shared precompute (also used by the render walk) so the effective-type rule lives once.
        Dim miscToParentEffective = BuildMiscToParentEffective(roots, res)

        Dim visited As New HashSet(Of UInteger)
        ' Queue of (FormID, parent effective type). Roots carry parentEff = -1.
        Dim queue As New Queue(Of (Fid As UInteger, ParentEff As Integer, Parent As UInteger))
        For Each fid In roots
            queue.Enqueue((fid, -1, 0UI))
        Next
        While queue.Count > 0
            Dim item = queue.Dequeue()
            Dim fid = item.Fid
            If Not visited.Add(fid) Then Continue While
            Dim hdpt = res.Hdpt(fid)
            If hdpt Is Nothing Then Continue While

            ' Effective type via the shared rule (same one the render walk uses).
            Dim effectiveType = ResolveEffectivePartType(hdpt.TipoDeParte(), item.ParentEff, fid, miscToParentEffective)

            Yield New HdptChainEntry With {.Hdpt = hdpt, .EffectivePartType = effectiveType, .Fid = fid, .Parent = item.Parent}

            ' Children inherit this node's effective type (so a hairline under hair stays Hair).
            Dim childParentEff = If(effectiveType <> 0, effectiveType, item.ParentEff)
            If hdpt.PartesExtra() IsNot Nothing Then
                For Each extraFid In hdpt.PartesExtra()
                    If extraFid <> 0UI Then queue.Enqueue((extraFid, childParentEff, fid))
                Next
            End If
        End While
    End Function
End Module
