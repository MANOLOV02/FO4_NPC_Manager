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

''' <summary>Phase 2 of the MainForm split: NPC visual-state resolution (traits/inventory/model
''' template-chain walk, race fallbacks, skeleton key, leveled-NPC pick). Standalone class, DI via
''' constructor. Pure data resolution — no UI, no GL. See 61-perf-mainform-split.</summary>
Friend NotInheritable Class NpcStateResolver
    Private ReadOnly _ctx As NpcRenderContext
    Private ReadOnly _materialResolver As NpcMaterialResolver
    Private ReadOnly _appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset)
    Private ReadOnly _lvlnDataCache As Dictionary(Of UInteger, Canon.ILvln)
    Private ReadOnly _genderFilter As Func(Of MainForm.GenderFilterMode)
    Private ReadOnly _resolveLmSkinTemplate As Func(Of String, LmSkinTemplate)
    ''' <summary>pre-S7 paso 6 (6.0.1): THE GAME'S GENERATOR (<see cref="GeneradorDelJuego"/>, std::mt19937 + the exe's entries), the one
    ''' source of every draw of a resolution: the leveled lists, the Object Template's combination and its «Don't Use All», the worn ARMO's.
    ''' Without <see cref="SetSeed"/> it is seeded once per process from a non-deterministic source (as the app's New Random() before).
    ''' §3q (rev6-19 of the reviewer): ONE instance for the process and ONE lock, its <see cref="GeneradorDelJuego.Bloque"/>: a whole
    ''' resolution's (a) the 13 slots' lists and (b) the NPC's combination with its «Don't Use All» (ResolveNPCBaseState), rev6-36 each
    ''' outfit (OTFT) whole with the leveled-list law (OutfitResolver: Default then Sleep, MainForm.AtuendoDelGesto), each worn ARMO's
    ''' (c) (MainForm.VestirParaRender), the collector's reading of an election (NpcMeshCollector), the store of the garments without an
    ''' election and the multi-selection's pick take it; SetSeed re-seeds this instance under it (before: two locks, _rngLock and Bloque,
    ''' and draws with none).</summary>
    Private Shared ReadOnly _rng As New GeneradorDelJuego()

    ''' <summary>Fija la semilla del generador para que una corrida sea REPRODUCIBLE (los arneses): un A/B del render compara dos árboles
    ''' del código sobre el MISMO sujeto. pre-S7 paso 6: es el seed(s) de la norma sobre el generador del juego (6.0.1), así que con la
    ''' misma semilla la sucesión es la del juego. rev6-36: también la del atuendo (OutfitResolver tira de este generador; no hay otro).</summary>
    Public Shared Sub SetSeed(seed As Integer)
        _rng.Resembrar(BitConverter.ToUInt32(BitConverter.GetBytes(seed), 0))
    End Sub

    ''' <summary>The session's generator (the view's worn ARMO draw from it too, VestirParaRender). Its draws that must be one sequence go
    ''' under its <see cref="GeneradorDelJuego.Bloque"/> (rev6-19).</summary>
    Friend Shared ReadOnly Property Generador As GeneradorDelJuego
        Get
            Return _rng
        End Get
    End Property

    ''' <summary>§3q (rev6-27): Ent(n) of the session's generator under its lock - the app's own gestures that draw (the multi-selection's
    ''' pick, MainForm.PickRenderTargetFromSelection), so every draw of the app has one source.</summary>
    Friend Shared Function SortearDeLaSesion(n As Integer) As Integer
        SyncLock _rng.Bloque
            Return _rng.Ent(n)
        End SyncLock
    End Function

    ''' <summary>pre-S7 paso 6d, THE GARMENT WITHOUT AN ELECTION (user decisions of 9-dic, pre_s7\decisiones_usuario.md:141 «Como el juego»
    ''' and :143 «Sí, así»): the session's store ARMO -> election of the garments that reach the collector with no election in the state
    ''' (OutfitPicker_Form's row through EmisionDeArmo, the Tools that ask the collector with a bare state). The game gives every item that
    ''' enters a container ONE combination (the selector 0x1402550F0 and its 5 callers, re\paso6\prenda_sin_instancia\re.md; the ARMO callers
    ''' with a NULL context, 0x14034FC7F..88): here the same seat as the NPC's (ObjectTemplateSelectorLaw.ResolverArmo, null context) and
    ''' the same draw (the session's generator <see cref="_rng"/>, the one of the NPC's random button, rv-67 / P6-2). A worn ARMO's election
    ''' (NPCVisualState.EleccionesDeRopa, VestirParaRender) wins over this one: the collector asks this store only without it. Lives for the
    ''' session only (never saved); the NPC's random button draws them again (<see cref="ResortearPrendasSinEleccion"/>); a stored election
    ''' that can no longer come out (a load order whose records changed the ARMO's Object Template) is drawn again with the notice of P6-2.
    ''' Guarded by the generator's lock (<see cref="GeneradorDelJuego.Bloque"/>, rev6-19): the read and the draw are one step with the
    ''' generator they share.</summary>
    Private Shared ReadOnly _prendasSinEleccion As New Dictionary(Of UInteger, ObjectTemplateSelectorLaw.Eleccion)

    ''' <summary>THE ONE ENTRY of <see cref="_prendasSinEleccion"/>: the election of an ARMO that has none in the state. The stored one is the
    ''' anchor (kept while it can come out, ObjectTemplateSelectorLaw.Resolver); none stored, the law draws it from the session's generator
    ''' and it is stored. <paramref name="aviso"/>: the P6-2 notice of a stored election that could not come out (re-rolled), else Nothing.
    ''' Nothing for an ARMO without an Object Template (SSE has none: re\paso6\prenda_sin_instancia\re.md).</summary>
    Friend Shared Function EleccionDePrendaSinEleccion(armo As Canon.ArmoFO4, pm As PluginManager, ByRef aviso As String) As ObjectTemplateSelectorLaw.Eleccion
        aviso = Nothing
        If armo?.Combinations Is Nothing OrElse armo.Combinations.Count = 0 Then Return Nothing
        SyncLock _rng.Bloque
            Dim ancla As ObjectTemplateSelectorLaw.Eleccion = Nothing
            _prendasSinEleccion.TryGetValue(armo.FormID, ancla)
#If DEBUG Then
            ' mutant prenda-resortea (6d, EstadoAbGate --selector [prenda-sin-eleccion]): the store does not keep the election, every
            ' query draws again
            If NpcGateMutant.Activo("prenda-resortea") Then ancla = Nothing
#End If
            Dim e = ObjectTemplateSelectorLaw.ResolverArmo(armo, ObjectTemplateSelectorLaw.Contexto.Nulo, ancla, _rng, pm, aviso)
#If DEBUG Then
            ' mutant prenda-aviso-callado (6d, [prenda-sin-eleccion]): the stored election that cannot come out is re-rolled silently
            If NpcGateMutant.Activo("prenda-aviso-callado") Then aviso = Nothing
#End If
            _prendasSinEleccion(armo.FormID) = e
            Return e
        End SyncLock
    End Function

    ''' <summary>The NPC's random button (MainForm.ButtonRandomNPC_Click) and a new load order (MainForm.BuildNPCClassification): every
    ''' stored garment election is drawn again at its next query.</summary>
    Friend Shared Sub ResortearPrendasSinEleccion()
        SyncLock _rng.Bloque
            _prendasSinEleccion.Clear()
        End SyncLock
    End Sub

#If DEBUG Then
    ''' <summary>EstadoAbGate --selector [prenda-sin-eleccion]: what the store holds for an ARMO (Nothing = none), and an election written
    ''' into it as a load order whose records changed would leave it (the stored index can no longer come out).</summary>
    Friend Shared Function PrendaEnElAlmacenParaArnes(armoFormID As UInteger) As ObjectTemplateSelectorLaw.Eleccion
        SyncLock _rng.Bloque
            Dim e As ObjectTemplateSelectorLaw.Eleccion = Nothing
            _prendasSinEleccion.TryGetValue(armoFormID, e)
            Return e
        End SyncLock
    End Function
    Friend Shared Sub GuardarPrendaParaArnes(armoFormID As UInteger, e As ObjectTemplateSelectorLaw.Eleccion)
        SyncLock _rng.Bloque
            _prendasSinEleccion(armoFormID) = e
        End SyncLock
    End Sub
#End If
    ''' <summary>Per-resolve cache of LVLN picks. When the same LVLN is encountered multiple times
    ''' during a single NPC resolution (e.g. Traits and Model both use same LVLN), the same NPC
    ''' is returned. This is how FO4 works: one random pick per LVLN per spawn.</summary>
    <ThreadStatic> Private Shared _lvlnPickCache As Dictionary(Of UInteger, UInteger)

    ''' <summary>Ancla de la hoja de LVLN para UNA resolucion. NO es una cache: no tiene vida mas alla
    ''' de la llamada, no es Shared y no es ThreadStatic — viaja por parametro porque
    ''' <see cref="ResolveNPCBaseState"/> corre bajo <c>Task.Run</c> (MainForm:5463, :5558, :9191) y el
    ''' preview principal y el de un editor pueden resolver a la vez.
    ''' <para>TRES estados: <b>Nothing</b> (el default del parametro) = deducir el ancla del host ·
    ''' <b><see cref="Reroll"/></b> (hoja en 0) = RE-SORTEAR · instancia con hoja = anclar.
    ''' Se modela con una CLASE y no con <c>UInteger?</c> a proposito: el ternario sobre Nullable
    ''' colapsa Nothing con 0, y 0 es un valor VALIDO ("no hay hoja") distinto de "no vino ancla".
    ''' Ver 00-reglas-vb-trampas-que-me-comi.</para>
    ''' <para>⛔⛔ pre-S7 paso 6d (rv6-09): EL ANCLA ES POR RANURA (<see cref="HojasPorRanura"/>: ranura -> (lista, hoja), las 13
    ''' ranuras que el estado publicado sorteo). Hasta 6d el ancla llevaba ademas los TERMINALES de Traits e Inventory y una ley
    ''' propia que buscaba la hoja que los reproducia (HojaDelAnclaPorTerminal, la transicion de 6b): se borraron, con sus campos.
    ''' Con «Calc For Each Template» dos ranuras de la misma lista tienen hojas distintas, y el terminal no las distingue.</para></summary>
    Friend NotInheritable Class LeveledLeafPin
        ''' <summary>pre-S7 paso 6 (rv-84): the election of the Object Template combination to keep (a gesture that is not a draw), Nothing =
        ''' draw. An Eleccion is immutable, so the pin stays immutable.</summary>
        Public ReadOnly OtEleccion As ObjectTemplateSelectorLaw.Eleccion
        ''' <summary>pre-S7 paso 6 (rv-84, P-ROPA): the worn ARMO's elections to keep, a read-only copy (no mutable dictionary lives in the
        ''' pin); empty = draw.</summary>
        Public ReadOnly EleccionesDeRopa As IReadOnlyDictionary(Of UInteger, ObjectTemplateSelectorLaw.Eleccion)
        ''' <summary>pre-S7 paso 6b (P6-5, rev6-09): the leaf of each slot to keep (slot -> (list, leaf)), a read-only copy; empty = the
        ''' slots draw (6d: the anchor is by slot only; the terminal anchors of Traits / Inventory were deleted).</summary>
        Public ReadOnly HojasPorRanura As IReadOnlyDictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))
        ''' <summary>pre-S7 paso 6, §3l (decision 2 of the coordinator): the selector's context the anchored combination was elected with
        ''' (the path of the roll that gave the slot-0 leaf, or the section-2 gesture's list path, with its epic keywords; immutable).
        ''' Nothing = none to keep (the context is computed from this resolution's slot 0). It is used only while the slot-0 leaf it came
        ''' with is kept (<see cref="ResolveNPCBaseState"/>).</summary>
        Public ReadOnly Contexto As ObjectTemplateSelectorLaw.Contexto
        ''' <summary>pre-S7 paso 6c (P-LTPT, rv-84): the anchored legendary template (LTPT), 0 = none. Only chosen by hand (the «[legendary]»
        ''' variant, 6e; by code until then); never drawn, so <see cref="Reroll"/> carries 0.</summary>
        Public ReadOnly Legendaria As UInteger
        ''' <summary>pre-S7 paso 6d (rv-82): the List level the anchored elections were made with (NPCVisualState.NivelDeLista); 0 = not
        ''' known (a pin built by hand). The resolution itself uses the session's level; the bake's state copies this one
        ''' (LecturaDeCadena.EleccionesPara).</summary>
        Public ReadOnly NivelDeLista As Integer
        ''' <summary>pre-S7 paso 6d (rv-82): the worn ARMO's context (NPCVisualState.ContextoLlkcDeRopa; rev6-36: the whole context of its
        ''' result of the leveled-list law), a read-only copy, so the bake's state carries the same as the view's.</summary>
        Public ReadOnly ContextoLlkcDeRopa As IReadOnlyDictionary(Of UInteger, ObjectTemplateSelectorLaw.Contexto)
        ''' <summary>§3q (rev6-20): <see cref="Contexto"/> came from a section-2 gesture (NPCVisualState.ContextoDelGestoDeLista).</summary>
        Public ReadOnly ContextoDelGestoDeLista As Boolean
        ''' <summary>pre-S7 paso 6e, rev6e-11 (user decision of 12-dic, pre_s7\decisiones_usuario.md:171): the slots of
        ''' <see cref="HojasPorRanura"/> whose leaf was CHOSEN BY HAND in «Variant» / «Outfit variant» (NPCVisualState.RanurasElegidasAMano),
        ''' a read-only copy; any other anchored leaf came out of a draw. Only a leaf chosen by hand is kept while it is only «[after
        ''' quest]» (<see cref="PuedeSalirAnclada"/>).</summary>
        Public ReadOnly RanurasAMano As IReadOnlyCollection(Of Integer)
        ''' <summary>Servoarmadura (propuesta_servoarmadura.md §3 «Las placas sorteadas quedan ancladas, como la realización del atuendo»): the
        ''' plates drawn from the stand's lists (MainForm.VestirServoarmadura), immutable; Nothing = draw them (the random gesture,
        ''' <see cref="Reroll"/>, or no stand).</summary>
        Public ReadOnly PlacasDelMueble As MainForm.PlacasSorteadas
        ''' <summary>What the actor's pieces put on it, drawn (NPCVisualState.ForcedItems; MainForm.PrendasDeLasPiezas); Nothing = draw it.</summary>
        Public ReadOnly ForcedItems As MainForm.ForcedItems
        Public Sub New(Optional otEleccion As ObjectTemplateSelectorLaw.Eleccion = Nothing,
                       Optional eleccionesDeRopa As IDictionary(Of UInteger, ObjectTemplateSelectorLaw.Eleccion) = Nothing,
                       Optional hojasPorRanura As IDictionary(Of Integer, (Lista As UInteger, Hoja As UInteger)) = Nothing,
                       Optional contexto As ObjectTemplateSelectorLaw.Contexto = Nothing,
                       Optional legendaria As UInteger = 0UI,
                       Optional nivelDeLista As Integer = 0,
                       Optional contextoLlkcDeRopa As IDictionary(Of UInteger, ObjectTemplateSelectorLaw.Contexto) = Nothing,
                       Optional contextoDelGestoDeLista As Boolean = False,
                       Optional ranurasAMano As IEnumerable(Of Integer) = Nothing,
                       Optional placasDelMueble As MainForm.PlacasSorteadas = Nothing,
                       Optional forcedItems As MainForm.ForcedItems = Nothing)
            Me.PlacasDelMueble = placasDelMueble
            Me.ForcedItems = forcedItems
            Me.HojasPorRanura = New ObjectModel.ReadOnlyDictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))(
                If(hojasPorRanura Is Nothing, New Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))(),
                   New Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))(hojasPorRanura)))
            ' only a slot that has an anchored leaf can carry «by hand»
            Dim aMano As New SortedSet(Of Integer)
            If ranurasAMano IsNot Nothing Then
                For Each r In ranurasAMano
                    If Me.HojasPorRanura.ContainsKey(r) Then aMano.Add(r)
                Next
            End If
            Me.RanurasAMano = New ObjectModel.ReadOnlyCollection(Of Integer)(aMano.ToList())
#If DEBUG Then
            ' mutant ancla-con-diccionario (6d, [elecciones-aisladas]): the anchor wraps the state's own dictionaries instead of a copy, so a
            ' later change of the state moves the anchor
            If NpcGateMutant.Activo("ancla-con-diccionario") Then
                If hojasPorRanura IsNot Nothing Then Me.HojasPorRanura = New ObjectModel.ReadOnlyDictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))(hojasPorRanura)
            End If
#End If
            Me.OtEleccion = otEleccion
            Me.EleccionesDeRopa = New ObjectModel.ReadOnlyDictionary(Of UInteger, ObjectTemplateSelectorLaw.Eleccion)(
                If(eleccionesDeRopa Is Nothing, New Dictionary(Of UInteger, ObjectTemplateSelectorLaw.Eleccion)(),
                   New Dictionary(Of UInteger, ObjectTemplateSelectorLaw.Eleccion)(eleccionesDeRopa)))
            Me.Contexto = contexto
            Me.ContextoDelGestoDeLista = contexto IsNot Nothing AndAlso contextoDelGestoDeLista
            Me.Legendaria = legendaria
            Me.NivelDeLista = nivelDeLista
            ' a Contexto is immutable: the dictionary is a copy
            Dim ctxRopa As New Dictionary(Of UInteger, ObjectTemplateSelectorLaw.Contexto)
            If contextoLlkcDeRopa IsNot Nothing Then
                For Each kv In contextoLlkcDeRopa
                    ctxRopa(kv.Key) = kv.Value
                Next
            End If
            Me.ContextoLlkcDeRopa = New ObjectModel.ReadOnlyDictionary(Of UInteger, ObjectTemplateSelectorLaw.Contexto)(ctxRopa)
        End Sub

        ''' <summary>⛔ THE ONE PLACE where a gesture that is not a draw builds its anchor from a published state (plan «6a»: «los gestos que
        ''' no son de azar arman el ancla desde el estado publicado»): every election the state carries - the leaf of each slot, the
        ''' combination and its context, the worn ARMO's, the legendary - as a read-only copy. MainForm (LoadNPCOnDemandAsyncFromExisting),
        ''' the resolver's own fallback to the host's state, and the harnesses call it; a field added to the anchor is added HERE, once.
        ''' Nothing = no state on screen: an anchor with nothing to keep (the resolution draws).</summary>
        Public Shared Function DelEstado(estado As MainForm.NPCVisualState) As LeveledLeafPin
            If estado Is Nothing Then Return New LeveledLeafPin()
            Return New LeveledLeafPin(estado.ObjectTemplateEleccion, estado.EleccionesDeRopa, estado.HojasPorRanura,
                                      estado.ObjectTemplateContexto, estado.Legendaria, estado.NivelDeLista, estado.ContextoLlkcDeRopa,
                                      estado.ContextoDelGestoDeLista, estado.RanurasElegidasAMano, estado.PlacasDelMueble, estado.ForcedItems)
        End Function

        ''' <summary>§3q (rev6-20; user decision of 9-dic, pre_s7\decisiones_usuario.md:145 «Como el juego»): THE CLICK ON AN NPC IN
        ''' SECTION 1 is the NPC chosen directly (the NPC callers with the EMPTY context ask «only Default», 0x14030A18D..1A8), even when
        ''' its leaf was drawn from a list in section 2 before: the anchor of the state on screen (<see cref="DelEstado"/>) WITHOUT the
        ''' context of that section-2 gesture, so the NPC's own resolution gives the context (its own slot 0: empty without a list) and an
        ''' anchored combination that is no longer a candidate is drawn again with the notice of P6-2. A context of the NPC's own roll (no
        ''' gesture) is kept, as in a repaint. Nothing = no state on screen.</summary>
        Public Shared Function DelClicEnLaSeccion1(estado As MainForm.NPCVisualState) As LeveledLeafPin
            If estado Is Nothing Then Return Nothing
            Dim quitar = estado.ContextoDelGestoDeLista
#If DEBUG Then
            ' mutant seccion1-con-contexto-del-gesto (§3q, EstadoAbGate --listas [seccion1-directo]): the click keeps the gesture's context
            ' (the defect of rev6-20)
            If NpcGateMutant.Activo("seccion1-con-contexto-del-gesto") Then quitar = False
#End If
            If Not quitar Then Return DelEstado(estado)
            Return New LeveledLeafPin(estado.ObjectTemplateEleccion, estado.EleccionesDeRopa, estado.HojasPorRanura,
                                      Nothing, estado.Legendaria, estado.NivelDeLista, estado.ContextoLlkcDeRopa,
                                      ranurasAMano:=estado.RanurasElegidasAMano, placasDelMueble:=estado.PlacasDelMueble, forcedItems:=estado.ForcedItems)
        End Function

        ''' <summary>pre-S7 paso 6e (propuesta §2.10.4 «Elegir una entrada la ancla en NPCVisualState (rv-84) con el nivel de la sesión, como
        ''' cualquier elección»; user decision P6e-1 of 11-dic, pre_s7\decisiones_usuario.md:161): THE CHOICE IN «Variant» / «Outfit variant»,
        ''' a gesture that is not a draw: the anchor of the state on screen (<see cref="DelEstado"/>) with the leaf of <paramref name="cambios"/>
        ''' (slot -> (list, leaf)) and the legendary <paramref name="legendaria"/> (0 = none). When slot 0's leaf or the legendary changes, the
        ''' actor is another one: its combination and the context it was elected with are not kept (the new Traits terminal's combination is
        ''' elected by the law with the new leaf's context, ResolveNPCBaseState); every other election of the state is kept. rev6e-11: the
        ''' slots of <paramref name="cambios"/> are chosen by hand (<see cref="RanurasAMano"/>); the others keep their origin.</summary>
        Public Shared Function DeUnaVariante(estado As MainForm.NPCVisualState,
                                             cambios As IDictionary(Of Integer, (Lista As UInteger, Hoja As UInteger)),
                                             legendaria As UInteger) As LeveledLeafPin
            Dim b = DelEstado(estado)
            Dim hojas As New Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))(b.HojasPorRanura)
            Dim aMano As New HashSet(Of Integer)(b.RanurasAMano)
            Dim otroActor = legendaria <> b.Legendaria
            For Each kv In cambios
                Dim antes As (Lista As UInteger, Hoja As UInteger)
                If kv.Key = 0 AndAlso Not (b.HojasPorRanura.TryGetValue(0, antes) AndAlso antes.Equals(kv.Value)) Then otroActor = True
                hojas(kv.Key) = kv.Value
                aMano.Add(kv.Key)
            Next
            Return New LeveledLeafPin(If(otroActor, Nothing, b.OtEleccion), b.EleccionesDeRopa, hojas, If(otroActor, Nothing, b.Contexto),
                                      legendaria, b.NivelDeLista, b.ContextoLlkcDeRopa, Not otroActor AndAlso b.ContextoDelGestoDeLista, aMano,
                                      b.PlacasDelMueble, If(otroActor, Nothing, b.ForcedItems))
        End Function

        ''' <summary>El gesto de azar: las dos cadenas y la combinacion vuelven a sortear.</summary>
        Public Shared ReadOnly Reroll As New LeveledLeafPin()
    End Class

    Public Sub New(ctx As NpcRenderContext, materialResolver As NpcMaterialResolver,
                   appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset),
                   lvlnDataCache As Dictionary(Of UInteger, Canon.ILvln),
                   genderFilter As Func(Of MainForm.GenderFilterMode),
                   resolveLmSkinTemplate As Func(Of String, LmSkinTemplate))
        _ctx = ctx
        _materialResolver = materialResolver
        _appliedPresets = appliedPresets
        _lvlnDataCache = lvlnDataCache
        _genderFilter = genderFilter
        _resolveLmSkinTemplate = resolveLmSkinTemplate
    End Sub

    ''' <summary>Resolve the NPC's base visual state (traits + model, without outfit expansion).</summary>
    ''' <param name="host">The render host this resolution feeds. Supplies the host-scoped outfit
    ''' preview override (Edit Outfit picker) so the preview never mutates the shared overlay. Pass the
    ''' host being rendered into (<c>_renderHost</c> for the main preview).</param>
    ''' <param name="pin">Ancla de la hoja de LVLN. <c>Nothing</c> = deducirla del propio
    ''' <paramref name="host"/> · <see cref="LeveledLeafPin.Reroll"/> = re-sortear (boton de azar, nodo
    ''' LVLN) · instancia con hoja = anclar a esa (un host de editor nace vacio, asi que el llamador le
    ''' pasa la hoja del preview principal). Ver <see cref="LeveledLeafPin"/>.</param>
    ''' <summary>El resolvedor de LM SkinTemplate con la firma del DELEGADO que pide el overlay.
    ''' `_resolveLmSkinTemplate` es un `Func(Of String, LmSkinTemplate)`, y VB no convierte solo
    ''' entre un `Func` y un delegado CON NOMBRE aunque la firma coincida.</summary>
    Private Function ResolverLmSkinTemplate(templateId As String) As LmSkinTemplate
        If _resolveLmSkinTemplate Is Nothing Then Return Nothing
        Return _resolveLmSkinTemplate(templateId)
    End Function

    Friend Function ResolveNPCBaseState(npc As NPC_Data, host As NpcRenderHost,
                                        Optional pin As LeveledLeafPin = Nothing,
                                        Optional gesto As GestoDeLista = Nothing) As MainForm.NPCVisualState
        ' Fresh LVLN pick cache for this resolution — ensures consistent picks across categories
        _lvlnPickCache = New Dictionary(Of UInteger, UInteger)()
        _contextoDeRasgos = ObjectTemplateSelectorLaw.Contexto.Vacio
        _hojasPorRanura = New Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))()
        _legendariaDeLaResolucion = 0UI

        ' ⛔ LA HOJA QUE ESTA EN PANTALLA GANA. La ley ya existia y estaba escrita en UN solo lugar
        ' (MainForm.ResolveLvlnPick_Friend, :9270-9292: "the leaf currently ON SCREEN wins ... rolling
        ' AGAIN would pin the actor to a DIFFERENT leaf -- they would edit face A and get face B"), pero
        ' solo la consumia NpcTemplateMaterializer.MakeCategoryOwn: el RENDER volvia a sortear, y el
        ' editor abria sobre una hoja distinta a la que el usuario estaba mirando (EditFace_Form:4841 al
        ' mostrarse y :4763 en cada FullReload -> MainForm:9192 -> aca).
        ' MEDIDO sobre el corpus real: 1134 NPC de FO4 y 1306 de SSE tienen 2+ resultados posibles en su
        ' cadena de Traits; de esos, 565/993 cambian de PNAM, 424/548 de GENERO y 75/447 de RAZA entre
        ' una resolucion y la siguiente.
        ' Se lee de `host.LastRenderedState`, que es el estado del ULTIMO render terminado de ESTE host:
        ' no es una cache nueva, es el mismo dato que ya alimenta ResolveLvlnPick_Friend.
        ' pre-S7 paso 6 (rv-84): the elections on screen are anchored like the leaves (a gesture that is not a draw keeps them; the random
        ' gesture, LeveledLeafPin.Reroll, draws them again)
        ' Without a pin, the anchor is the state on screen of this host for the same root (a repaint), built by the ONE function that
        ' builds an anchor from a state (LeveledLeafPin.DelEstado). If/Else explicito, NO ternario: ver el doc de LeveledLeafPin.
        If pin Is Nothing Then
            Dim mostrado As MainForm.NPCVisualState = Nothing
            If host IsNot Nothing Then mostrado = host.LastRenderedState
            If mostrado IsNot Nothing AndAlso mostrado.RootNpcFormID = npc.FormID Then
                pin = LeveledLeafPin.DelEstado(mostrado)
            End If
        End If
        Dim anclaOt As ObjectTemplateSelectorLaw.Eleccion = Nothing
        Dim anclasRopa As IEnumerable(Of KeyValuePair(Of UInteger, ObjectTemplateSelectorLaw.Eleccion)) = Nothing
        Dim anclasRanura As IReadOnlyDictionary(Of Integer, (Lista As UInteger, Hoja As UInteger)) = Nothing
        Dim anclasAMano As IReadOnlyCollection(Of Integer) = Nothing
        Dim anclaContexto As ObjectTemplateSelectorLaw.Contexto = Nothing
        Dim legendaria As UInteger = 0UI
        If pin IsNot Nothing Then
            anclaOt = pin.OtEleccion
            anclasRopa = pin.EleccionesDeRopa
            anclasRanura = pin.HojasPorRanura
            anclasAMano = pin.RanurasAMano
            anclaContexto = pin.Contexto
            legendaria = pin.Legendaria
        End If
#If DEBUG Then
        ' mutant ot-gesto-resortea (6a, [ot-sorteo]; sonda_paso6 modo ot-gesto-resortea): a gesture that is not a draw draws the combination
        ' and its «Don't Use All» again, following the same sequence of the generator
        If NpcGateMutant.Activo("ot-gesto-resortea") Then anclaOt = Nothing
        ' mutant repintado-sin-contexto (§3l, EstadoAbGate --listas [repintado-estable]): the anchor loses the combination's context, so a
        ' repaint elects with the context of the root's own slot 0 (the defect the coordinator's decision 2 closed)
        If NpcGateMutant.Activo("repintado-sin-contexto") Then anclaContexto = Nothing
        ' mutant legendaria-en-sorteo (6c, [ltpt]): the random gesture gives the legendary (the record's LTPT) instead of never
        If NpcGateMutant.Activo("legendaria-en-sorteo") AndAlso pin Is LeveledLeafPin.Reroll Then
            Dim fo4 = TryCast(npc.Record, Canon.NpcFO4)
            If fo4 IsNot Nothing AndAlso fo4.LegendaryTemplatePresente Then legendaria = fo4.LegendaryTemplate
        End If
#End If

        ' pre-S7 paso 6b (6.0.2 (a)): the lists of the 13 slots, in order 0..12, BEFORE the chains are walked (sonda_paso6\sonda6.py:456-490):
        ' each slot's leaf in the state (HojasPorRanura); the anchors per slot from the pin (or the state on screen, above)
        Dim avisosDeRanuras As New List(Of ResolutionNotice)
        Dim ranura0Conservada As Boolean
        Dim ranurasAMano As New HashSet(Of Integer)
        ' §3q (rev6-19): (a) the 13 slots' lists and (b) the NPC's combination with its «Don't Use All» are ONE uninterrupted sequence of the
        ' session's generator (6.0.2), under its one lock; the walk in between does not draw (its lists come from (a): _lvlnPickCache)
        Dim gen = Generador
        SyncLock gen.Bloque
        _hojasPorRanura = SortearRanuras(npc, NivelDeLaSesion, anclasRanura, anclasAMano, avisosDeRanuras,
                                         legendaria, ranura0Conservada, ranurasAMano)
        _legendariaDeLaResolucion = legendaria

        Dim warnings As New List(Of ResolutionNotice)
        Dim traits = ResolveTraitsStateFromNPC(npc.FormID, warnings)
        Dim inventory = ResolveInventoryStateFromNPC(npc.FormID, warnings)

        If traits Is Nothing Then traits = NpcStateFactory.CreateOwnTraitsState(npc, _ctx.PluginManager)
        If inventory Is Nothing Then inventory = NpcStateFactory.CreateOwnInventoryState(npc)

        ' ⛔⛔ LA SOMBRA SE CONSTRUYE ACA y el estado es su PROYECCION: es el ORDEN DEL BAKE
        ' (`FaceGenBuilder` arma la sombra y despues los fallbacks). El render lo tenia al reves —
        ' armaba el estado del `traits` del walk y recien despues miraba el overlay— y de ahi nacian
        ' las dos re-sustituciones de raza a mano y la divergencia del MWGT parcial.
        Dim genderOverrideActive As Boolean = host IsNot Nothing AndAlso host.PreviewGenderOverride.HasValue

        ' El TERMINAL de la cadena de Traits. Puede no resolver (plugin faltante, LVLN sin hojas): en
        ' ese caso el propio NPC hace de terminal, que es lo que el motor tambien termina usando.
        Dim terminal = _ctx.GetParsedNpc(traits.SourceFormID)
        If terminal Is Nothing Then terminal = npc

        ' ⛔⛔ LA HERENCIA AL DIBUJAR. La clave del overlay sigue siendo el ROOT -- lo que el usuario
        ' authoreo es de X -- pero un heredero NO se dibuja solo con eso: las categorias que el bucket Traits
        ' copia salen del TERMINAL (de su overlay si lo declara, si no de su record), y las que no se heredan
        ' siguen saliendo de X. Con la autoria pelada, un heredero SIN overlay propio se dibujaba con las
        ' categorias VACIAS de X en vez de con las de su plantilla.
        ' ⛔ Para un NO heredero se devuelve la MISMA INSTANCIA de la autoria, no un clon:
        ' sigue leyendo la bolsa viva, asi que los dos Cancel de editor -- que reemplazan la entrada sin
        ' re-renderizar -- siguen viendose de inmediato.
        ' ⛔ Es la AUTORIA y nada mas: la herencia la resuelve la base. Aca se llamaba a una sobrecarga
        ' que recibia el terminal, el juego y un lector de records y no usaba ninguno de los tres.
        Dim presetDeDibujo = NpcRecordOverlay.OverlayDeAutoria(npc.FormID, _appliedPresets)

        ' Bajo override de genero NO se estampa el overlay: es identidad del genero ORIGINAL (head
        ' parts, pesos, piel, tinte) y re-inyectaria justo lo que el bloque de abajo limpia.
        ' ⛔⛔ LA BASE, y de aca sale todo. Antes la sombra se armaba sobre el record ENTERO del terminal,
        ' y el bit 0 NO copia el record entero: un heredero se dibujaba con las capas de tinte de su plantilla
        ' en Skyrim y con los morfos de region y su intensidad en Fallout — tres canales que el motor le deja
        ' PROPIOS. Medido: en SSE el camino del bit 0 no toca +0x260 ni para leer; en FO4 el MRSV vive en
        ' +0x2D8, se escribe por `sub_14065EC00`, y ninguno de sus 7 llamadores esta en ese camino.
        ' ⛔ El terminal va con SU overlay (`SombraDelTerminal`): si el usuario le cargo un preset a la
        ' plantilla, los que heredan de ella tienen que seguirla.
        ' ⛔ EL TERMINAL QUE ALIMENTA LA BASE SE DECIDE UNA VEZ, en su propia variable: de él sale la base Y la
        ' mitad de su FECHA (`NPCVisualState.BaseArmadaDesdeTerminal`), y con la condición escrita dos veces la
        ' fecha podía sellar un terminal distinto del que se usó.
        ' ⛔ NO hace falta preguntar además si `terminal` cayó a `npc` (que es lo que hace unas líneas arriba
        ' cuando la cadena no resuelve): en ese caso `traits.SourceFormID` YA es el del propio NPC
        ' --`ResolveTraitsStateFromNPC` cae a `CreateOwnTraitsState(npc, pm)`--, así que la condición de acá lo excluye
        ' sola. Se probó a agregar ese tercer término y era código muerto.
        Dim terminalDeLaBase As NPC_Data = Nothing
        If traits.SourceFormID <> 0UI AndAlso traits.SourceFormID <> npc.FormID Then
            terminalDeLaBase = terminal
        End If
        Dim laBase = NpcRecordOverlay.BaseDeDibujo(npc, NpcRecordOverlay.SombraDelTerminal(
                               terminalDeLaBase,
                               _appliedPresets, _ctx.PluginManager,
                               New NpcRecordOverlay.ResolveLmSkinTemplateDelegate(AddressOf ResolverLmSkinTemplate),
                               AddressOf _ctx.ParseRaceCanonCached,
                               _ctx.HeadParts))
        ' ⛔ Bajo override de genero se dibuja la MISMA base, sin overlay -- no el terminal pelado, que
        ' seria una segunda base para el mismo NPC.
        Dim shadow = If(genderOverrideActive, laBase,
                        NpcRecordOverlay.AplicarOverlay(laBase, presetDeDibujo, npc.FormID,
                                                        _ctx.PluginManager,
                                                        New NpcRecordOverlay.ResolveLmSkinTemplateDelegate(
                                                            AddressOf ResolverLmSkinTemplate),
                                                        AddressOf _ctx.ParseRaceCanonCached,
                                                        resHeadParts:=_ctx.HeadParts))

        ' ⛔ El terminal se lo pasa EL QUE LO CAMINO. Ver el parametro.
        Dim proy = NpcStateFactory.ProyectarEstado(shadow, _ctx.PluginManager, npc, inventory, presetDeDibujo,
                                                   laBase, npc, terminalDeLaBase, traits.SourceFormID)
        Dim state = proy.Estado
        ' ⛔ El preset de dibujo VIAJA en el estado, y SOLO cuando el NPC hereda. Asi ningun consumidor
        ' vuelve a derivar herencia por su cuenta -- con nueve derivandola cada uno por su lado, el mismo NPC
        ' se dibujaba distinto segun por que camino se hubiera repintado.
        ' ⛔ Para un NO heredero se deja en Nothing A PROPOSITO: el consumidor cae a la bolsa VIVA, y por eso
        ' los dos Cancel de editor -- que reemplazan la entrada del diccionario SIN re-renderizar -- se ven de
        ' inmediato. Un clon guardado aca los dejaria dibujando un preset viejo.
        ' ⛔ La base viaja SIEMPRE, herede o no: para un no heredero es su propio record, y tenerla
        ' igualmente evita que el consumidor tenga que preguntarse si hereda -- que es exactamente lo que
        ' hacia que once de ellos derivaran la herencia por su cuenta.
        ' ⛔⛔ NI LA BASE NI SU FECHA SE SELLAN ACA: las tres las pone `ProyectarEstado` (arriba), que es la sede
        ' donde la base entra al estado, y las pone JUNTAS. Acá había un `state.RecordBase = laBase` que era un
        ' no-op --el 5º parámetro de la fábrica ya es `laBase`-- pero dejaba DOS dueños de la mitad del par: el día
        ' que la fábrica reciba otra cosa en `recordBase`, el estado quedaría con la base de una y la fecha de
        ' otra, y la fecha diría "vigente" sobre una base que no es la fechada. Sin un solo aviso.
        ' ⛔ `traits` se REASIGNA: el estado salio de la SOMBRA, y todo lo que sigue tiene que ver el
        ' mismo `traits` del que salio, o vuelve la divergencia por dos fuentes.
        traits = proy.Traits

        ' "Show other gender" preview (ARMA/ARMO editors): render a DEFAULT actor of the target gender
        ' for this NPC's race — NOT the source NPC with a flipped bit. The source NPC's head parts, face
        ' texture, hair color, skin ARMO and body weights are gender-specific identity baked/authored for
        ' its ORIGINAL gender, so wipe them here and let ApplyRaceFallbacks (below) repopulate all of them
        ' from the RACE defaults for the TARGET gender. Downstream, everything gender-dependent keys off
        ' state.IsFemale: skeleton (ResolveSkeletonKey), height + body-weight bone-scaling (AlturaDelActor /
        ' ResolveBodyWeightData pick the RACE Male/Female block), body mesh (MOD2/MOD3), skin TXST
        ' (NAM0/NAM1) and material swaps (MO2S/MO3S). Gender-specific face morphs (chargen MSDK/MSDV +
        ' FMRS face bones) and the NPC FaceGen head are suppressed in the render orchestrator when the
        ' override is active (RenderCurrentStateAsync useFaceGen gate, BuildRenderPlan boneMorphsEnabled
        ' gate; BuildFaceMorphResolver: FO4 early-return, SSE sigue con applyChargenMorphs:=False para
        ' que el SkinnyMorph del weight — per-actor, válido cross-gender — siga aplicando y la cabeza no
        ' abra costura contra el cuerpo _0/_1), so the head shows the race default without the
        ' original gender's baked face. HOST-SCOPED: the main render leaves PreviewGenderOverride Nothing,
        ' so this whole block is inert there.
        ' (`genderOverrideActive` se declara arriba: la sombra ya lo necesita.)
        If genderOverrideActive Then
            state.IsFemale = host.PreviewGenderOverride.Value
            state.HeadPartFormIDs.Clear()
            state.HeadTextureFormID = 0UI
            state.HairColorFormID = 0UI
            state.SkinFormID = 0UI
            ' Null the NPC's MWGT so ResolveBodyWeights (inside ApplyRaceFallbacks) falls back to the
            ' RACE default weights for the target gender instead of reusing the source gender's values.
            traits.WeightThin = Nothing
            traits.WeightMuscular = Nothing
            traits.WeightFat = Nothing
        End If

        ' ⛔⛔ La limpieza de la lista de partes (sacar los ceros y los repetidos) ESTABA ACA, o sea
        ' FUERA de la sede, y por eso solo la hacia el render: el horneado y el preview de piel llaman a
        ' `ApplyRaceFallbacks` directo y se quedaban con la lista sucia. Medido por G16-d: 147 NPC de
        ' Skyrim horneaban con una parte de cabeza REPETIDA. Ahora vive adentro.
        Dim pielPedida = state.SkinFormID
        ApplyRaceFallbacks(state, traits, _ctx.PluginManager, AddressOf _ctx.ParseRaceCanonCached, AddressOf EsUnaPrenda)

        ' Apply per-NPC LooksMenu overlay (if any) AFTER the template chain + race fallbacks ran.
        ' This is what makes the preset visible in the preview: HeadParts / HairColor / Weight in
        ' the state would otherwise come from the model/traits template source. The morph and tint
        ' overlays live in ApplyPresetOverlayToNpcData (consumed by BuildFaceMorphResolver and
        ' TryApplyFaceTints) — same mechanism, different access point.
        ' Skipped entirely under a gender override: the LM overlay is the source actor's own-gender
        ' identity (head parts / weights / skin / tint), which would re-inject exactly what the block
        ' above wiped for the "other gender" default-actor preview.
        Dim overlayPreset As LooksmenuLoader.LooksmenuPreset = Nothing
        ' ⛔⛔ EL MISMO preset que compuso la sombra, no la autoria pelada. Este bloque re-pisa sobre el
        ' estado head parts, color de pelo, pesos, piel y FTST -- las CINCO cosas que el bucket Traits
        ' copia -- y leyendo la autoria le devolvia a un heredero los valores de X sobre una sombra que ya
        ' traia los del terminal. Para un NO heredero `OverlayDeDibujo` devuelve la MISMA INSTANCIA que
        ' `OverlayDeAutoria`, asi que ahi no cambia nada: la diferencia es exactamente el heredero.
        ' ⛔ Con esto se vuelve cierta la frase de `OverlayDeDibujo` -- "ningun consumidor deriva
        ' herencia por su cuenta" -- que hasta aca no lo era.
        overlayPreset = presetDeDibujo
        If Not genderOverrideActive AndAlso overlayPreset IsNot Nothing Then
            If overlayPreset.HeadPartFormIDs.Count > 0 Then
                state.HeadPartFormIDs = overlayPreset.HeadPartFormIDs.Where(Function(id) id <> 0UI).Distinct().ToList()
            End If
            If overlayPreset.HairColorFormID <> 0UI Then
                state.HairColorFormID = overlayPreset.HairColorFormID
            End If
            ' SSE RaceMenu absolute hair tint (packed RGB from the .jslot) — precedence over the CLFM at
            ' hair-material resolution (ResolveHairTintColor). SSE-only; Nothing on FO4 / presets without hairColor.
            If overlayPreset.SseHairColorRgb.HasValue Then state.SseHairColorRgb = overlayPreset.SseHairColorRgb
            If overlayPreset.WeightThin.HasValue Then state.WeightThin = overlayPreset.WeightThin.Value
            If overlayPreset.WeightMuscular.HasValue Then state.WeightMuscular = overlayPreset.WeightMuscular.Value
            If overlayPreset.WeightFat.HasValue Then state.WeightFat = overlayPreset.WeightFat.Value

            ' Skin overrides — same precedence the NpcRecordOverlay shadow applies, but on the
            ' state level. ResolveTraitsStateFromNPC re-parses the raw NPC by FormID (chain walk)
            ' and never sees the overlay, so without this block ResolveActorSkinTextureSet ends
            ' up reading state.SkinFormID = raw NPC.WNAM and the body/hands skin doesn't change.
            '   1) NPC.WNAM record override: SkinFormIDOverride.HasValue → take that value
            '      (Some(0) intentionally clears, downstream ApplyRaceFallbacks already substituted
            '      RACE.WNAM on raw zero so we re-trigger the same fallback here).
            '   2) LM SkinTemplate (F4SE bundle) wins after — mirrors SkinInterface.cpp:316-320.
            '      Bundle's face TXST + head/headRear HDPT live in shadow.HeadTextureFormID /
            '      shadow.HeadPartFormIDs; those flow into the state via the model/traits chain
            '      already (HeadPartFormIDs were just overwritten above; HeadTextureFormID is set
            '      below if the LM template carries one).
            If overlayPreset.SkinFormIDOverride.HasValue Then
                Dim raceRec2 = _ctx.PluginManager.GetRecord(state.RaceFormID)
                pielPedida = overlayPreset.SkinFormIDOverride.Value
                state.SkinFormID = If(raceRec2 Is Nothing OrElse raceRec2.Header.Signature <> "RACE", pielPedida, PielOLaDeLaRaza(pielPedida, _ctx.ParseRaceCanonCached(raceRec2), AddressOf EsUnaPrenda))
            End If
            ' Face TXST del preset (.jslot actor.headTexture, skee64 PresetInterface.cpp:158-160 escribe
            ' npc->headData->headTexture). Sin esto el preset se HORNEABA y se escribía al ESP —el shadow lo
            ' aplica en NpcRecordOverlay:199-205— pero NO se veía en el preview: RENDER ≠ BAKE. El comentario de
            ' precedencia de ese shadow (:187-194) ya describía este paso como si existiera acá; ahora existe.
            '
            ' PRECEDENCIA idéntica a la del shadow, por construcción: se aplica ACÁ y el bloque de la plantilla
            ' LM de abajo lo pisa ⇒ LM SkinTemplate > preset .jslot headTexture > raw NPC.FTST.
            '
            ' GAME-AWARENESS: el reparto es por ORIGEN DEL DATO, no por un If de juego.
            '   • Los dos juegos → Edit Face ("Head texture (FTST)") y Copy Look pueblan `HeadTextureFormIDOverride`.
            '   • SSE → además el `.jslot` (actor.headTexture). FO4 → además `_npcm_HeadTexture` del JSON de la app.
            '   • FO4 → la plantilla LM (bundle f4ee) = el bloque de abajo, que corre DESPUÉS y le gana a esta rama.
            ' NO se agrega un gate `If isSse` a propósito: el shadow del BAKE tampoco lo tiene, y gatear un
            ' solo lado volvería a abrir la divergencia render/bake que este mismo fix cierra.
            '
            ' TRI-ESTADO (espejo exacto de NpcRecordOverlay :192-205, que es el camino del BAKE):
            '   Nothing → no participa, se conserva lo que dejó ApplyRaceFallbacks.
            '   <> 0    → override explícito.
            '   = 0     → clear explícito (ver el bloque de abajo, que NO es simétrico y por eso está comentado).
            ' El gate es `.HasValue`, NO `<> 0UI`: sobre un nullable esa comparación da Boolean? y colapsa
            ' Nothing con 0 — o sea, deja el clear indistinguible de "sin override", que es el bug original.
            If overlayPreset.HeadTextureFormIDOverride.HasValue Then
                Dim ovFtst As UInteger = overlayPreset.HeadTextureFormIDOverride.Value
                state.HeadTextureFormID = ovFtst
                ' Explicit VIAJA CON el valor: declara "este face TXST es del ACTOR", que es lo que le gana al
                ' HDPT.TNAM en ResolveTextureSet. Ver el invariante documentado en CloneVisualState.
                state.ExplicitHeadTextureFormID = ovFtst
                If ovFtst = 0UI Then
                    ' CLEAR EXPLÍCITO — y acá NO alcanza con dejar los dos campos en 0.
                    ' ApplyRaceFallbacks corrió ANTES que este bloque (:114 vs :126) y, cuando el FTST crudo era 0,
                    ' ya sustituyó el DefaultFaceTexture de la raza sobre HeadTextureFormID (:382-392, las DOS
                    ' ramas: la de `HeadPartFormIDs.Count = 0` y el `ElseIf`, que es la que corre en el caso
                    ' común de un NPC CON head parts y la que este bloque re-implementa). El clear
                    ' llega DESPUÉS, así que hay que RE-DISPARAR ese mismo fallback: sin esto HeadTextureFormID
                    ' queda en 0 mientras el BAKE —que resuelve el shadow primero y corre ApplyRaceFallbacks
                    ' después (FaceGenBuilder :752 → :766)— sí obtiene el DFT ⇒ RENDER ≠ BAKE.
                    ' Es EXACTAMENTE el mismo movimiento, por la misma causa de orden, que el clear de skin de
                    ' :152-160 (Some(0) → re-sustituir RACE.WNAM).
                    '
                    ' Se resuelve CONTRA LA RAZA, no con un 0 hardcodeado, y el CLEAR SÓLO SACA EL PRIMER ESCALÓN.
                    ' La precedencia que aplica acá es la de SSE — `FTST > DFT[sexo propio] > HDPT.TNAM`,
                    ' NpcMaterialResolver :458. NO decir "RE de ambos binarios": bajo FO4 lo IMPLEMENTADO es
                    ' `FTST > TNAM > DFTM (si TNAM=0)` (:488), y la lectura DFT>TNAM que sugiere el RE del CK está
                    ' marcada ahí mismo como SIN MEDIR y no aplicada. Lo único RE-verificado en ambos binarios es
                    ' que el DFT no cruza de género (ver el bloque de ApplyRaceFallbacks), que es otra cosa.
                    ' Qué ve el usuario, entonces, depende de la raza:
                    '   • RACE con DFTM/DFTF → la cara cae al DefaultFaceTexture de la raza, y ResolveTextureSet
                    '     SÍ arma capa aux (:468, rama `RACE.DFTM(Face-aux)`, que existe también en SSE).
                    '   • RACE sin DFT (el caso de las razas custom tipo UBE) → queda 0, no hay capa aux,
                    '     isFaceTextureSource=False y el HDPT.TNAM se aplica COMPLETO, incluido TX03=_sk.
                    ' NO decir "en SSE los RACE no traen DFT": el campo DFTM/DFTF lo declaran los DOS juegos
                    ' (mismo campo, subrecord propio de cada uno), y hay casos SSE medidos que los traen (ver el
                    ' ManakinRace de NpcMaterialResolver). El comportamiento correcto sale de respetar la ley, no
                    ' de suponer 0.
                    Dim raceRecFtst = _ctx.PluginManager.GetRecord(state.RaceFormID)
                    If raceRecFtst IsNot Nothing AndAlso raceRecFtst.Header.Signature = "RACE" Then
                        Dim raceFtst = _ctx.ParseRaceCanonCached(raceRecFtst)
                        ' DFTM/DFTF: cada juego lo declara con su propio nombre generado.
                        Dim raceFtstFo4 = TryCast(raceFtst, Canon.RaceFO4)
                        Dim raceFtstSse = TryCast(raceFtst, Canon.RaceSSE)
                        If raceFtstFo4 IsNot Nothing Then
                            state.HeadTextureFormID = If(state.IsFemale, raceFtstFo4.FemaleDefaultFaceTexture, raceFtstFo4.MaleDefaultFaceTexture)
                        ElseIf raceFtstSse IsNot Nothing Then
                            state.HeadTextureFormID = If(state.IsFemale, raceFtstSse.FemaleHeadDataDefaultFaceTextureFemale, raceFtstSse.MaleHeadDataDefaultFaceTextureMale)
                        End If
                    End If
                End If
            End If

            If Not String.IsNullOrEmpty(overlayPreset.SkinTemplateId) Then
                Dim tpl = _resolveLmSkinTemplate(overlayPreset.SkinTemplateId)
                If tpl IsNot Nothing Then
                    If tpl.SkinArmoFormID <> 0UI Then
                        state.SkinFormID = tpl.SkinArmoFormID
                        pielPedida = tpl.SkinArmoFormID
                    End If
                    Dim genderIdx As Integer = If(state.IsFemale, 1, 0)
                    If tpl.FaceTxstFormID(genderIdx) <> 0UI Then
                        state.HeadTextureFormID = tpl.FaceTxstFormID(genderIdx)
                        ' Explicit VIAJA CON el valor: es lo que declara "este face TXST es del ACTOR, no el
                        ' default de la raza", y de eso depende que ResolveTextureSet le gane al HDPT.TNAM
                        ' (:584). Esta línea corre DESPUÉS de ApplyRaceFallbacks —que ya fijó Explicit desde el
                        ' FTST crudo—, así que sin actualizarlo el par queda incoherente: HeadTextureFormID =
                        ' plantilla LM pero Explicit = FTST crudo, y el resolver aplicaría el FTST pisando la
                        ' plantilla que el usuario acaba de elegir.
                        ' Es lo que YA hace el BAKE: NpcRecordOverlay:205 mete el TXST de la plantilla en
                        ' shadow.HeadTextureFormID y ApplyRaceFallbacks se lo copia a Explicit (≠0 ⇒ no entra el
                        ' fallback DFTM) ⇒ en el bake la plantilla SIEMPRE le gana al TNAM. RENDER == BAKE.
                        state.ExplicitHeadTextureFormID = tpl.FaceTxstFormID(genderIdx)
                    End If
                    ' HDPT replacements — the helper reads each new HDPT's own PartType to
                    ' decide which slot to replace, engine-faithful per SkinInterface.cpp:292.
                    NpcRecordOverlay.ApplyLmHdptReplacementPublic(state.HeadPartFormIDs, tpl.HeadHdptFormID(genderIdx), _ctx.HeadParts)
                    NpcRecordOverlay.ApplyLmHdptReplacementPublic(state.HeadPartFormIDs, tpl.HeadRearHdptFormID(genderIdx), _ctx.HeadParts)
                End If
            End If

            ' Default outfit (NPC.DOFT) override — set by the Edit Outfit picker. Applied at the
            ' state level so BuildOutfitComboEntries (called right after ResolveNPCBaseState in
            ' LoadNPCOnDemandAsyncFromExisting) re-samples the chosen OTFT and the render consumes it.
            '   value <> 0 → OTFT override   ·   value = 0 → no outfit (naked)   ·   Nothing → preserve.
            If overlayPreset.DefaultOutfitFormIDOverride.HasValue Then
                state.DefaultOutfitFormID = overlayPreset.DefaultOutfitFormIDOverride.Value
            End If
            ' Sleep outfit (NPC.SOFT) override — set by the NPC Editor's Inventory tab. Applied at the state
            ' level so BuildOutfitComboEntries re-samples the chosen OTFT into the outfit combo (mirror of DOFT).
            If overlayPreset.SleepOutfitFormIDOverride.HasValue Then
                state.SleepOutfitFormID = overlayPreset.SleepOutfitFormIDOverride.Value
            End If

            ' Body/face skin-tone parity. The face compositor consumes overlay tint layers via
            ' ApplyPresetOverlayToNpcData, so the face picks up the preset's skin tone. The body
            ' compositor (TryApplyBodySkinSoftLight) reads state.TextureLightingColor — which
            ' otherwise stays the original NPC's QNAM and produces a face/body tone mismatch.
            ' Derive an effective TextureLightingColor from the preset's slot 12 SkinTone tint
            ' (resolved via ResolveNpcSkinToneColor: same CLFM/TEND lookup the face compositor
            ' uses) so both meshes composite against the same colour. LooksMenu in-game gets
            ' parity for free because the engine reads from the actor's tint array, which the
            ' preset just rewrote — we have to re-derive it manually because QNAM is a vanilla
            ' record-level field that LooksMenu doesn't serialize.
            ' El ajuste manual del tono del cuerpo tiene que estar EN el state antes de resolver: el resolver
            ' del cuerpo lo lee de ahi. Se clona para que el state de un render no comparta instancia con el
            ' overlay que el editor esta moviendo.
            state.SkinToneOffset = SkinToneQnamOffset.CloneOrNothing(overlayPreset.SkinToneOffset)
            ' ⛔⛔ MIENTRAS HEREDA NO SE RE-DERIVA: el bit 0 COPIA el QNAM (0x1403BE09A en SSE,
            ' 0x140651552 en FO4), asi que el tono del cuerpo de un heredero es el de su plantilla y no algo
            ' que haya que recalcular. Esta era la SEGUNDA sede de esa ley -- la otra vive en
            ' `NpcRecordOverlay.AplicarOverlay` y ya estaba guardada; esta no, y con dos dueños la guarda de
            ' uno no sirve de nada.
            ' ⛔ Sin la guarda el efecto es VISIBLE y al reves de la ley: la base de un heredero de Skyrim ya
            ' no trae las capas de tinte de la plantilla (el bit 0 no las copia), asi que el compositor no
            ' encuentra capa de tono y cae al CLFM DEFAULT DE LA RAZA. Un heredero con cualquier overlay
            ' —hasta uno vacio, que lo instala elegir un atuendo— dibujaba el cuerpo con el tono de la raza
            ' en vez del de su plantilla, y la cara seguia con el de la plantilla: costura en el cuello.
            ' ⛔ La ley de "de que record sale el tono" NO se repite aca: vive en
            ' `ResolveNpcBodySkinToneColor`, que para un heredero deriva del tinte de su PLANTILLA --que es
            ' el que su cara muestra-- y para el resto del propio record. Repetirla seria un segundo dueño.
            ' ⛔ Este comentario decia que el core "devuelve Nothing para un heredero" y era FALSO desde
            ' que la rama existe: lo cazo el revisor. Un comentario que describe la ley de ayer manda al
            ' proximo lector a buscar un camino que no esta.
            ' gd-12 §10.2.4: en Skyrim SE el core aplica el predicado unico del recalculo (NpcRecordOverlay.DerivaElQnam) sobre el
            ' NPC cuyo record resuelve -el propio o la plantilla del heredero-, asi que aca llega el QNAM que el guardado le deja al
            ' juego: el derivado si lo recalcula, el que carga el juego si no. Fallout 4 sin cambio.
            Dim presetSkin = _materialResolver.ResolveNpcBodySkinToneColor(state)
            If presetSkin.HasValue Then
                state.HasTextureLighting = True
                state.TextureLightingColor = presetSkin.Value
            End If
        End If

        ' Out-of-band outfit preview (Edit Outfit picker) — applied LAST and scoped to the host being
        ' rendered into, so it NEVER touches the shared overlay (_appliedPresets): browsing outfits in
        ' the picker leaves the main render's committed state untouched. Inert on the main host
        ' (OutfitPreviewActive=False). Value: Nothing → raw record DOFT · 0 → naked · fid → OTFT/draft.
        If host IsNot Nothing AndAlso host.OutfitPreviewActive Then
            state.DefaultOutfitFormID = If(host.OutfitPreviewOverride, inventory.DefaultOutfitFormID)
        End If

        ' Head parts EXTRA del preview (editor de head parts) — mismo alcance y mismo lugar que el
        ' preview de atuendos de arriba: AL FINAL y scopeado al host, así que no toca el overlay
        ' compartido. Inerte en el host principal.
        ' ⛔⛔ SE COMPONE CON LA LEY, no se agrega a la lista. `ResolverPartesDeCabeza` decide el slot:
        ' así sale gratis que un Misc sea aditivo, que el tipo 5 acumule, y que un head part de un tipo
        ' que el NPC ya tiene REEMPLACE en vez de duplicar — que es lo que el usuario espera ver. Un
        ' `AddRange` dejaría dos del mismo tipo y `ganador(0)` se quedaría con el viejo: el preview no
        ' mostraría el cambio y parecería que el editor no hace nada.
        If host IsNot Nothing AndAlso host.PreviewExtraHeadPartFormIDs IsNot Nothing AndAlso
           host.PreviewExtraHeadPartFormIDs.Count > 0 Then
            Dim fuentesPv As New List(Of Canon.FuenteDePartes)
            fuentesPv.Add(New Canon.FuenteDePartes("estado", New List(Of UInteger)(state.HeadPartFormIDs), False))
            fuentesPv.Add(New Canon.FuenteDePartes("previewExtra",
                                                   New List(Of UInteger)(host.PreviewExtraHeadPartFormIDs), False))
            state.HeadPartFormIDs = Canon.ResolverPartesDeCabeza(
                fuentesPv, Function(f) _ctx.HeadParts.Hdpt(f))
            ' ⛔⛔ Y SE VERIFICA QUE EL PEDIDO SOBREVIVIÓ A LA COMPOSICIÓN. Sin esto, los dos modos de
            ' fracaso son MUDOS y se ven iguales entre sí y iguales a «no pasó nada»:
            '   (a) la sede no resuelve el FormID ⇒ `ResolverPartesDeCabeza` lo DESCARTA en silencio,
            '       que es lo que su propia ley declara;
            '   (b) resuelve pero es de un tipo CON SLOT que ya está ocupado por lo que el estado trae
            '       ⇒ pierde la disputa y gana el del estado, porque la fuente de más prioridad se
            '       queda con el slot ENTERO.
            ' En los dos casos el usuario ve el preview igual que antes de pedir el extra, sin un solo
            ' aviso — y es exactamente el síntoma que reportó siete veces. El log no lo arregla, pero
            ' deja de ser invisible: quien mire el log sabe CUÁL de los dos pasó.
            For Each pedido In host.PreviewExtraHeadPartFormIDs
                If pedido = 0UI OrElse state.HeadPartFormIDs.Contains(pedido) Then Continue For
                Dim vistaPedida = _ctx.HeadParts.Hdpt(pedido)
                If vistaPedida Is Nothing Then
                    Logger.LogLazy(Function() $"[PREVIEW-EXTRA] 0x{pedido:X8} NO entró al estado: la sede no lo " &
                                              $"resuelve (ni borrador ni record), así que la composición lo descartó.")
                Else
                    ' ⛔⛔ ACÁ DECÍA «ese slot ya lo ocupa lo que el NPC trae — la fuente de más
                    ' prioridad se queda con el slot entero», Y ESO ES IMPOSIBLE POR LA LEY. `previewExtra`
                    ' ES la fuente de más prioridad — se agrega ÚLTIMA y `ResolverPartesDeCabeza` barre las
                    ' fuentes al revés (`For i = fuentes.Count - 1 To 0 Step -1`) —, o sea que NUNCA puede
                    ' perder contra `estado`. Escribí el motivo sin medirlo contra la ley que ya estaba en
                    ' el árbol, en el mismo diagnóstico que agregué para que el fracaso dejara de ser
                    ' invisible: un aviso con la causa equivocada es peor que no tenerlo, porque manda a
                    ' buscar donde no está.
                    '   El ÚNICO camino real a este `Else` es que la clasificación lo DESCARTE, y eso pasa
                    ' cuando el record no declara `PNAM` ⇒ `TipoDeParte()` da **-1**. Por eso el texto dice
                    ' eso y no otra cosa, y por eso imprime el tipo: si alguna vez sale distinto de -1, la
                    ' ley cambió y este mensaje es el primero que hay que releer.
                    Dim tipoPedido = Canon.CanonInterpretacion.TipoDeParte(vistaPedida)
                    Logger.LogLazy(Function() $"[PREVIEW-EXTRA] 0x{pedido:X8} ('{If(vistaPedida.EditorID, """")}') " &
                                              $"resuelve pero NO entró al estado: tipo de parte {tipoPedido}. Con -1 el " &
                                              $"record NO declara PNAM y la composición lo DESCARTA; con cualquier otro " &
                                              $"valor la ley de prioridad cambió y hay que releerla.")
                End If
            Next
        End If

        ' pre-S7 paso 6a (6.0.2 (b); ObjectTemplateSelectorLaw): THE COMBINATION OF THE NPC, after the lists (a): the Object Template of the
        ' Traits terminal (it rides Use Traits), with the context of the slot-0 chain (0x140309F6C..F7E: only slot 0 copies its context;
        ' a directly chosen NPC has the empty one), Ent(n) and its «Don't Use All». The election lives in the state (rv-84); the pieces are
        ' built from it by NpcMeshCollector (no draw there).
        state.NivelDeLista = NivelDeLaSesion
        state.Legendaria = legendaria
        ' servoarmadura (§3): the anchored plates; VestirServoarmadura draws them again when there are none or the stand is another
        state.PlacasDelMueble = If(pin Is Nothing, Nothing, pin.PlacasDelMueble)
        state.ForcedItems = If(pin Is Nothing, Nothing, pin.ForcedItems)      ' and what its pieces had put on it (MainForm.PrendasDeLasPiezas)
        state.HojasPorRanura.Clear()
        For Each kv In _hojasPorRanura
            state.HojasPorRanura(kv.Key) = kv.Value
        Next
        ' rev6e-11: the slots whose leaf chosen by hand was kept (a re-rolled one is a draw again)
        state.RanurasElegidasAMano.Clear()
        state.RanurasElegidasAMano.UnionWith(ranurasAMano)
        state.AbilityVisuals = VisualesDeSusHabilidades(npc, state.RaceFormID, warnings)
        AvisarDeLaPiel(pielPedida, state.SkinFormID, warnings)
        ' §3r (rev6-26): the resolution's map (list -> leaf), every list the slots and the chains of Traits, Inventory and Spell List touched, COPIED (the
        ' thread's cache is reset by the next resolution or a harness walking alone on this thread)
        state.HojasPorLista.Clear()
        For Each kv In _lvlnPickCache
            state.HojasPorLista(kv.Key) = kv.Value
        Next
        state.Avisos.AddOnce(avisosDeRanuras)
        state.Avisos.AddOnce(warnings)                       ' what the chains of Traits and Inventory could not find
        If gesto IsNot Nothing Then state.Avisos.AddOnce(gesto.Avisos)
        state.EleccionesDeRopa.Clear()
        If anclasRopa IsNot Nothing Then
            ' the worn ARMO's elections on screen: VestirParaRender keeps those that can still come out (P-ROPA, rv-84)
            For Each kv In anclasRopa
                state.EleccionesDeRopa(kv.Key) = kv.Value
            Next
        End If
        If state.ObjectTemplateCombinations.Count > 0 Then
            Dim aviso As String = Nothing
            ' the section-2 gesture's roll gives the context (its list's path wins over the leaf's own slot 0, sonda6.py:505); a gesture that
            ' is not a draw keeps the context the anchored combination was elected with while the slot-0 leaf it came with is kept (§3l,
            ' decision 2 of the coordinator: the repaint after the section-2 gesture, or of a leaf whose roll path differs from the first
            ' depth-first path, re-elected with another context), at the list level of this resolution (rv-87; 0x140317E81..E91); a
            ' re-rolled slot 0 gives the context of the new roll
            If gesto IsNot Nothing Then
                state.ObjectTemplateContexto = gesto.Contexto
                state.ContextoDelGestoDeLista = True
            ElseIf anclaContexto IsNot Nothing AndAlso ranura0Conservada Then
                state.ObjectTemplateContexto = anclaContexto.ConNivel(CUInt(Math.Max(1, state.NivelDeLista)))
                state.ContextoDelGestoDeLista = pin IsNot Nothing AndAlso pin.ContextoDelGestoDeLista
            Else
                state.ObjectTemplateContexto = ContextoDeRasgos()
                state.ContextoDelGestoDeLista = False
            End If
            state.ObjectTemplateEleccion = ObjectTemplateSelectorLaw.ResolverNpc(state.ObjectTemplateCombinations, state.AttachParentSlotFormIDs,
                                                                              state.RaceFormID, state.ObjectTemplateContexto, anclaOt,
                                                                              gen, _ctx.PluginManager, aviso)
            If aviso IsNot Nothing Then state.Avisos.AddOnce(ResolutionNotice.Info($"{NpcManagerFormat.DescribeNpc(npc)}: {aviso}"))
        End If

        Return state
        End SyncLock
    End Function

    ''' <summary>The «List level» of the session (P-NIVEL, 6c): <see cref="Config_App.Setting_ListLevel"/>, never below 1 (0x140317E81..E91).
    ''' Writing it does not save config.json: the bar's control saves it (MainForm), a harness only sets it for its run.</summary>
    Friend Shared Property NivelDeLaSesion As Integer
        Get
            Return Math.Max(1, If(Config_App.Current Is Nothing, 1, Config_App.Current.Setting_ListLevel))
        End Get
        Set(value As Integer)
            If Config_App.Current IsNot Nothing Then Config_App.Current.Setting_ListLevel = Math.Max(1, value)
        End Set
    End Property

    ''' <summary>pre-S7 paso 6a: the selector's context of the NPC (0x140309B10 -> 0x140309F6C..F7E): the context of the result of its slot 0
    ''' if that chain went through a leveled list in this resolution, else the empty one (a directly chosen NPC: «only Default»).
    ''' rev6-37: written once per resolution by <see cref="SortearRanuras"/> (<see cref="ContextoDeLaHoja"/>).</summary>
    Private Function ContextoDeRasgos() As ObjectTemplateSelectorLaw.Contexto
        Return If(_contextoDeRasgos, ObjectTemplateSelectorLaw.Contexto.Vacio)
    End Function

    ''' <summary>rev6-37 (revisor\implementacion_paso6_r1.md, «Diseño de rev6-36»): the context of a leaf of <paramref name="lista"/> has ONE
    ''' seat. A drawn leaf: its result's own context (<see cref="LeveledListLaw.Resultado.Contexto"/>: the innermost roll's level or the epic
    ''' one, the epic flag, the LLKC pairs in the engine's order). An anchored or filtered leaf (the state keeps the list and the leaf, not the
    ''' roll): its first depth-first path (<see cref="CaminoHasta"/>), each list's LLKC (the outermost wins) at the list level, without epic
    ''' (sonda6.py:471, :482). The default object or no actor: the empty one (sonda6.py:565). SSE has no Object Template: the empty one.</summary>
    Private Function ContextoDeLaHoja(juego As LeveledListLaw.Juego, lista As UInteger, hoja As UInteger, porDefecto As UInteger, nivel As Integer,
                                      rodado As ObjectTemplateSelectorLaw.Contexto) As ObjectTemplateSelectorLaw.Contexto
        If juego = LeveledListLaw.Juego.SkyrimSE Then Return ObjectTemplateSelectorLaw.Contexto.Vacio
        If rodado IsNot Nothing Then Return rodado
        If hoja = 0UI OrElse hoja = porDefecto Then Return ObjectTemplateSelectorLaw.Contexto.Vacio
        Dim camino = CaminoHasta(lista, hoja, New HashSet(Of UInteger)())
        If camino.Count = 0 Then Return ObjectTemplateSelectorLaw.Contexto.Vacio
        Dim pm = _ctx.PluginManager
        Return ObjectTemplateSelectorLaw.Contexto.DeLaCadena(
            camino.Select(Function(l) DirectCast(ObjectTemplateSelectorLaw.LlkcDe(pm.GetRecord(l), pm), IEnumerable(Of (Palabra As UInteger, Chance As UInteger)))),
            CUInt(Math.Max(1, nivel)), Nothing)
    End Function

    ''' <summary>The selector's context of THIS resolution's slot-0 leaf; per resolution like <see cref="_lvlnPickCache"/>. Written where the
    ''' slot-0 leaf is chosen (<see cref="SortearRanuras"/>).</summary>
    <ThreadStatic> Private Shared _contextoDeRasgos As ObjectTemplateSelectorLaw.Contexto
    ''' <summary>pre-S7 paso 6b: the leaf of each slot of THIS resolution (slot -> (list, leaf)), per resolution like
    ''' <see cref="_lvlnPickCache"/>; the chains of Traits and Inventory read it (<see cref="FuenteDelRender"/>).</summary>
    <ThreadStatic> Private Shared _hojasPorRanura As Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))

    ''' <summary>The slots' names (NPC_TemplateCategory 0..12): the one seat of a slot's name for the notices, the dropdowns' tooltips and
    ''' the bar's «Slot» (MainForm.RearmarVariant; rev6e-09).</summary>
    Friend Shared Function NombreDeRanura(c As Integer) As String
        Return CType(c, NPC_TemplateCategory).ToString()
    End Function

    ''' <summary>A notice of what the game does too, once per resolution (a list asked by several slots rolls once and must not repeat it).</summary>
    Private Shared Sub AgregarAviso(avisos As List(Of ResolutionNotice), texto As String)
        avisos.AddOnce(ResolutionNotice.Info(texto))
    End Sub

    ''' <summary>The EditorID of a record of the load order for a notice (its FormID if it has none).</summary>
    Private Function EditorIdDe(fid As UInteger) As String
        Dim r = If(fid = 0UI, Nothing, _ctx.PluginManager.GetRecord(fid))
        If r IsNot Nothing AndAlso Not String.IsNullOrEmpty(r.EditorID) Then Return r.EditorID
        Return fid.ToString("X8")
    End Function

    ''' <summary>pre-S7 paso 6b/6c (P-LVLN, propuesta §2.10.4): the state shows NO ACTOR - a slot's list gave nothing and there is no
    ''' default object: SSE deletes the reference (0x1401DCBA0 -> 0x1401DCEE0, rv31fo4\r5_lvln_sse.md §1.5; the one TPLT of a TES5 NPC
    ''' is every slot's list, so any slot's empty roll is the reference's); in FO4 only if the load order has no
    ''' FallBackLeveledActorBase_DO. The view draws nothing and shows the state's notice.</summary>
    Friend Shared Function SinActor(state As MainForm.NPCVisualState) As Boolean
        Return state IsNot Nothing AndAlso state.HojasPorRanura.Values.Any(Function(x) x.Hoja = 0UI)
    End Function

    ''' <summary>The game of a resolution (the NPC record's schema).</summary>
    Private Shared Function JuegoDe(npc As NPC_Data) As LeveledListLaw.Juego
        Return If(NpcTemplateMaterializer.EsSse(npc.Record), LeveledListLaw.Juego.SkyrimSE, LeveledListLaw.Juego.Fallout4)
    End Function

    ''' <summary>The leveled-list law of this session at level <paramref name="nivel"/> (the lists parsed once in MainForm's cache).</summary>
    Friend Function LeyDeListas(juego As LeveledListLaw.Juego, nivel As Integer) As LeveledListLaw
        Return New LeveledListLaw(_ctx.PluginManager, juego, nivel, AddressOf LvlnCacheado)
    End Function

    Private Function LvlnCacheado(fid As UInteger) As Canon.ILvln
        Dim l As Canon.ILvln = Nothing
        If _lvlnDataCache.TryGetValue(fid, l) Then Return l
        Return Nothing
    End Function

    ''' <summary>The list in which the chain of slot <paramref name="c"/> of <paramref name="npc"/> ends (0x14030A660 link by link: the
    ''' slot's pointer TPTA[c] or TPLT while the link has the bit), or 0. Walked by the one seat of the chain
    ''' (<see cref="NpcTemplateMaterializer.ResolverCadena"/>) with a leaf policy that only NOTES the first list asked and stops there: no
    ''' leaf is drawn here, and the previous-bucket law (FO4, point 8) reads nothing (it reads the slots' leaves after the draw).</summary>
    Private Function ListaDeRanura(npc As NPC_Data, c As NPC_TemplateCategory) As UInteger
        Return NpcTemplateHelpers.ListaDeRanura(npc, c, AddressOf _ctx.GetParsedNpc, _ctx.PluginManager)
    End Function

    ''' <summary>pre-S7 paso 6c (P-LTPT): the list of slot <paramref name="c"/> when the legendary template <paramref name="ltpt"/> replaces
    ''' the root's template (0x140309DD8..DE0, without the root's bits; sonda6.py cadena(..., raiz_tpl)): the LTPT itself if it is a leveled
    ''' list; if it is an NPC_, the list its own chain of that slot ends in (the one seat of the chain, <see cref="ListaDeRanura"/>, which
    ''' looks at the LTPT NPC's bit for the slot, 0x140309770); 0 if none.</summary>
    Private Function ListaDeLaLegendaria(ltpt As UInteger, c As NPC_TemplateCategory) As UInteger
        Dim firma = NpcTemplateHelpers.FirmaDeRecord(_ctx.PluginManager)(ltpt)
        If String.Equals(firma, "LVLN", StringComparison.Ordinal) Then Return ltpt
        Dim n = _ctx.GetParsedNpc(ltpt)
        If n Is Nothing OrElse n.Record Is Nothing Then Return 0UI
        If Not NpcTemplateHelpers.HasTemplateFlag(n.Record.ConfigurationTemplateFlags, c) Then Return 0UI
        Return ListaDeRanura(n, c)
    End Function

    ''' <summary>pre-S7 paso 6c (P-LTPT): the legendary template of THIS resolution (0 = none), per resolution like
    ''' <see cref="_hojasPorRanura"/>; the render's chains replace the root's template with it (<see cref="FuenteDelRender"/>).</summary>
    <ThreadStatic> Private Shared _legendariaDeLaResolucion As UInteger

    ''' <summary>pre-S7 paso 6b (6.0.2 (a); sonda_paso6\sonda6.py:452-490): the leaves of the 13 slots of <paramref name="npc"/> in order
    ''' 0..12 (0x140309DD0..A00C). Each slot with the template bit whose chain ends in a list takes that list's leaf:
    ''' <list type="bullet">
    ''' <item>one roll per DISTINCT list (the map list -> result, 0x140309E4B..EA7, filled at 0x140309F5A), unless the NPC has «Calc For
    ''' Each Template» (ACBS bit 9, FO4 only: with it the map is neither read nor filled, 0x140309E33..E44 / 0x140309F35..F44, so each
    ''' slot rolls; P6-5, decided by the user on 9-dic);</item>
    ''' <item>the slot's anchor (a gesture that is not a draw) is kept if that leaf can still come out at the level (HojasPosibles, or the
    ''' default object when the list can give nothing); else it is re-rolled with a notice (P6-2 / rv-87);</item>
    ''' <item>with the app's gender filter (§2.10.4, decided 4-dic: the filter chooses among the leaves the law allows), slot 0 rolls
    ''' Ent(filtered count) over HojasPosibles in its order; none left: a notice and the law's roll;</item>
    ''' <item>else LeveledListLaw.Sortear; no leaf: FO4 the default object (0x140309F2E), SSE «no actor» (0).</item></list>
    ''' Slot 0's path and epic keywords feed the selector's context (FO4 0x140309F6C..F7E). The legendary template (FO4 0x140309DD8..DE0) enters
    ''' in 6c. pre-S7 paso 6d: an anchor is per slot only (the pin's HojasPorRanura, from the published state); the terminal-only anchor
    ''' of Traits / Inventory (HojaDelAnclaPorTerminal, the transition until 6d) was deleted. rev6e-09: without the legendary, the slots
    ''' and their lists are <see cref="ListasDeLasRanuras"/> (the one seat of «slot -> list» that the bar reads too). rev6e-11:
    ''' <paramref name="aMano"/> are the anchored slots chosen by hand; <paramref name="ranurasAMano"/> receives the ones whose leaf was kept.</summary>
    Private Function SortearRanuras(npc As NPC_Data, nivel As Integer,
                                    anclas As IReadOnlyDictionary(Of Integer, (Lista As UInteger, Hoja As UInteger)),
                                    aMano As IReadOnlyCollection(Of Integer),
                                    avisos As List(Of ResolutionNotice), legendaria As UInteger,
                                    ByRef ranura0Conservada As Boolean,
                                    ranurasAMano As HashSet(Of Integer)) As Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))
        Dim res As New Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))
        ' slot 0 is «kept» when it asks no list in this resolution nor in the anchor's, or its anchored leaf is kept (§3l, decision 2)
        ranura0Conservada = anclas Is Nothing OrElse Not anclas.ContainsKey(0)
        Dim ranura0DeAncla = False
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return res
        Dim juego = JuegoDe(npc)
        Dim ley = LeyDeListas(juego, nivel)
        Dim porDefecto = LeveledListLaw.HojaPorDefecto(_ctx.PluginManager, juego)
        Dim calcEach = CalculaCadaRanura(npc)
#If DEBUG Then
        ' mutant calc-each-una-tirada ([calc-each]; sonda_paso6 mode calc-each-una-tirada): the map always
        If NpcGateMutant.Activo("calc-each-una-tirada") Then calcEach = False
#End If
        Dim mapa As New Dictionary(Of UInteger, UInteger)
        ' rev6e-11: the lists whose leaf in the map is a leaf chosen by hand and kept (a slot that takes it from the map keeps it by hand too)
        Dim mapaAMano As New HashSet(Of UInteger)
        ' rev6e-09: without the legendary, the root's own slots and lists (the slot's template bit and the list its chain ends in)
        Dim propias = If(legendaria = 0UI, ListasDeLasRanuras(npc), Nothing)
        Dim gen = Generador
        SyncLock gen.Bloque
            For c = 0 To 12
                Dim cat = CType(c, NPC_TemplateCategory)
                Dim lista As UInteger
                If legendaria <> 0UI Then
                    ' P-LTPT (6c): with the legendary chosen, the root's template is the LTPT in the 13 slots WITHOUT looking at the bits
                    ' (0x140309DD8..DE0; sonda6.py:455-458, cadena(..., raiz_tpl)): the slot's list is the LTPT itself if it is a list,
                    ' else the list the LTPT NPC's own chain of that slot ends in (0x14030A660 link by link, by the one seat of the chain)
                    lista = ListaDeLaLegendaria(legendaria, cat)
                ElseIf Not propias.TryGetValue(c, lista) Then
                    Continue For
                End If
                If lista = 0UI Then Continue For
                Dim yaSorteada As UInteger
                If Not calcEach AndAlso mapa.TryGetValue(lista, yaSorteada) Then
                    res(c) = (lista, yaSorteada)
                    If mapaAMano.Contains(lista) Then ranurasAMano.Add(c)
                    Continue For
                End If
                Dim hoja As UInteger = 0UI
                Dim elegida = False
                Dim sinHoja = False
                Dim rodado As ObjectTemplateSelectorLaw.Contexto = Nothing
                Dim anc As (Lista As UInteger, Hoja As UInteger)
                Dim conAncla = anclas IsNot Nothing AndAlso anclas.TryGetValue(c, anc) AndAlso anc.Lista = lista
#If DEBUG Then
                ' mutant inventario-sin-ancla (§3q, rev6-31; EstadoAbGate G18 F6 (2a)): the LIST of the Inventory slot does not keep its anchored
                ' leaf. §3r: on the list, whichever slot draws it first - with one list asked by several slots (no «Calc For Each») the lowest
                ' slot draws it and the Inventory slot takes it from the map, so the mutant on slot 8 alone never reached F6 (2a)'s subject
                If conAncla AndAlso NpcGateMutant.Activo("inventario-sin-ancla") AndAlso
                   NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, NPC_TemplateCategory.Inventory) AndAlso
                   lista = ListaDeRanura(npc, NPC_TemplateCategory.Inventory) Then conAncla = False
#End If
                If conAncla Then
                    ' rev6e-11 (decisiones_usuario.md:171): a leaf chosen by hand is kept while it is only «[after quest]»; a drawn one is not
                    Dim elegidaAMano = aMano IsNot Nothing AndAlso aMano.Contains(c)
#If DEBUG Then
                    ' mutant marcada-sorteada-conservada (rev6e-11, EstadoAbGate --variant [variant-a-mano]): every anchored leaf counts as chosen by
                    ' hand, so a drawn leaf that is only «[after quest]» at the new level is kept, silently (the defect of rev6e-11)
                    If NpcGateMutant.Activo("marcada-sorteada-conservada") Then elegidaAMano = True
#End If
                    Dim pa = PuedeSalirAnclada(ley, lista, anc.Hoja, porDefecto, elegidaAMano)
                    Dim puede = pa.Puede
#If DEBUG Then
                    ' mutant ancla-imposible-callada (6c, [nivel-cambia]): the leaf that cannot come out at the new level is kept, silently
                    If NpcGateMutant.Activo("ancla-imposible-callada") Then puede = True
#End If
                    If puede Then
                        hoja = anc.Hoja : elegida = True
                        If c = 0 Then ranura0DeAncla = True
                        If pa.SinHoja Then sinHoja = True
                        If elegidaAMano AndAlso aMano IsNot Nothing AndAlso aMano.Contains(c) Then ranurasAMano.Add(c) : mapaAMano.Add(lista)
                    Else
                        ' rv-87 (propuesta §2.10.4): «<EDID>: <what> cannot come out at list level <N>; re-rolled.»
                        AgregarAviso(avisos, $"{NpcManagerFormat.DescribeNpc(npc)}: {NombreDeRanura(c)} leaf cannot come out at list level {nivel}; re-rolled.")
                    End If
                End If
                If Not elegida Then
#If DEBUG Then
                    If LeveledListLaw.MutanteCantidadPondera Then
                        ' the library's mutant cantidad-pondera (sonda mode cantidad-pondera): the base S6's rule, no gender filter, the
                        ' empty context
                        hoja = ley.SortearPonderadoPorCantidad(lista, gen).Hoja
                        If hoja = 0UI Then hoja = porDefecto
                        rodado = ObjectTemplateSelectorLaw.Contexto.Vacio
                        elegida = True
                    End If
#End If
                End If
                If Not elegida AndAlso cat = NPC_TemplateCategory.Traits Then
                    hoja = HojaFiltradaPorGenero(ley, lista, nivel, gen, avisos)
                    elegida = hoja <> 0UI
                End If
#If DEBUG Then
                ' 6e (propuesta §2.10.4, «Re-sorteo» and the check [variant]): mutant variant-marcadas-en-sorteo - the re-roll draws among the
                ' leaves that can come out AND the marked ones; mutant reroll-uniforme - uniform among the leaves that can come out (not the
                ' game's distribution, LeveledListLaw.Sortear). Both one Ent(n) of the session's generator
                If Not elegida AndAlso (NpcGateMutant.Activo("variant-marcadas-en-sorteo") OrElse NpcGateMutant.Activo("reroll-uniforme")) Then
                    Dim bolsa = ley.HojasPosibles(lista).Hojas.ToList()
                    If NpcGateMutant.Activo("variant-marcadas-en-sorteo") Then bolsa.AddRange(ley.HojasConOtroValorDeGlobal(lista))
                    If bolsa.Count > 0 Then hoja = bolsa(gen.Ent(bolsa.Count)) : elegida = True
                End If
#End If
                If Not elegida Then
                    Dim r = ley.Sortear(lista, gen)
                    avisos.AddOnce(r.Avisos)   ' rev6-44 / rev6-56 (decisiones_usuario.md:152; revisor implementacion_paso6_r1.md:328)
                    If r.Hoja <> 0UI Then
                        hoja = r.Hoja : rodado = r.Contexto
                    Else
                        hoja = porDefecto
                        rodado = ObjectTemplateSelectorLaw.Contexto.Vacio
                        sinHoja = True
                    End If
                End If
                If sinHoja Then
                    ' rv-88 / P-LVLN (propuesta §2.10.4): the list gives nothing at this level. FO4: the spawn puts the default object
                    ' FallBackLeveledActorBase_DO (0x140309F2E; DFOB 0EEF4C of the load order), and the view shows it with this notice;
                    ' SSE: the reference is deleted (0x1401DCBA0 -> 0x1401DCEE0 -> TESForm::SetDelete, rv31fo4\r5_lvln_sse.md §1.5): the
                    ' view shows no actor (MainForm.RenderCurrentStateAsync, SinActor) with this notice
                    If juego = LeveledListLaw.Juego.SkyrimSE OrElse porDefecto = 0UI Then
                        AgregarAviso(avisos, $"{NpcManagerFormat.DescribeNpc(npc)} spawns no actor at list level {nivel} (the game deletes the reference).")
                    Else
                        AgregarAviso(avisos, $"{NpcManagerFormat.DescribeNpc(npc)} gives nothing at list level {nivel}; the game spawns its fallback actor ({EditorIdDe(porDefecto)}).")
                    End If
                End If
                res(c) = (lista, hoja)
                If Not mapa.ContainsKey(lista) Then mapa(lista) = hoja
                If c = 0 Then
                    ' the context of slot 0 (rev6-37, the one seat): the roll's own context; an anchored or filtered leaf, the first
                    ' appearance in a depth-first walk, without epic; the default object or no actor, the empty one
                    _contextoDeRasgos = ContextoDeLaHoja(juego, lista, hoja, porDefecto, nivel, rodado)
                End If
            Next
        End SyncLock
        ' the per-list cache of the resolution (the chains read the leaf of a list asked by another slot, HojaDeLaResolucion; published as NPCVisualState.HojasPorLista): the map's
        ' first leaf of each list (with «Calc For Each» the leaf of the lowest slot that asked it)
        If res.ContainsKey(0) Then ranura0Conservada = ranura0DeAncla
        For Each kv In mapa
            _lvlnPickCache(kv.Key) = kv.Value
        Next
        Return res
    End Function

    ''' <summary>ACBS\Flags bit 9 «Calc For Each Template» (WbViews_FO4.vb:23326; [comp+8], comp = npc+0x68, 0x140309DF5), FO4 only: each
    ''' slot rolls its list (P6-5). The one reading of the bit: <see cref="SortearRanuras"/> and the bar's «Slot» / «Variant» (6e, user
    ''' decision P6e-1 of 11-dic, pre_s7\decisiones_usuario.md:161).</summary>
    Friend Shared Function CalculaCadaRanura(npc As NPC_Data) As Boolean
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return False
        Return JuegoDe(npc) = LeveledListLaw.Juego.Fallout4 AndAlso (npc.Record.ConfigurationFlags And &H200UI) <> 0UI
    End Function

    ''' <summary>⛔ THE ONE RULE of «an anchored leaf of <paramref name="lista"/> can still come out» (rv-87; propuesta §2.10.4 «Al cambiar el
    ''' List level»: «una hoja sin marca que ya no puede salir se re-sortea con aviso; una marcada se conserva mientras siga en
    ''' HojasConOtroValorDeGlobal del nivel nuevo»): a leaf of <see cref="LeveledListLaw.HojasPosibles"/> at the law's level; the default
    ''' object (FO4) or «no actor» (0) when the list can give nothing (rv-97 / rv-88: the «(nothing: ...)» entry, <c>SinHoja</c>,
    ''' <see cref="EsLaEntradaSinHoja"/>); a marked leaf while <see cref="LeveledListLaw.HojasConOtroValorDeGlobal"/> has it, ONLY if it was
    ''' chosen by hand (<paramref name="elegidaAMano"/>; rev6e-11, user decision of 12-dic, pre_s7\decisiones_usuario.md:171: a leaf that
    ''' came out of a draw and is only «[after quest]» at the new level is drawn again with the notice, like the outfits).
    ''' <see cref="SortearRanuras"/> and the section-2 node (MainForm.NumericListLevel_ValueChanged) ask it.</summary>
    Friend Shared Function PuedeSalirAnclada(ley As LeveledListLaw, lista As UInteger, hoja As UInteger, porDefecto As UInteger,
                                             elegidaAMano As Boolean) As (Puede As Boolean, SinHoja As Boolean)
        Dim hp = ley.HojasPosibles(lista)
        If hp.Hojas.Contains(hoja) Then Return (True, False)
        If EsLaEntradaSinHoja(hp, hoja, porDefecto) Then Return (True, True)
        If elegidaAMano AndAlso hoja <> 0UI AndAlso ley.HojasConOtroValorDeGlobal(lista).Contains(hoja) Then Return (True, False)
        Return (False, False)
    End Function

    ''' <summary>The one reading of «leaf <paramref name="hoja"/> of a list whose <see cref="LeveledListLaw.HojasPosibles"/> is
    ''' <paramref name="hp"/> is the «(nothing: ...)» / «(no actor)» entry» (rv-97 / rv-88): the list can give nothing and the leaf is the
    ''' default object (FO4 FallBackLeveledActorBase_DO, 0x140309F2E) or 0 (SSE), and it is not a leaf the list itself gives (an entry of the
    ''' list that is the default object is that leaf). <see cref="PuedeSalirAnclada"/> and <see cref="EntradaEnPantalla"/> read it.</summary>
    Private Shared Function EsLaEntradaSinHoja(hp As (Hojas As List(Of UInteger), PuedeVacio As Boolean), hoja As UInteger, porDefecto As UInteger) As Boolean
        Return hp.PuedeVacio AndAlso hoja = porDefecto AndAlso Not hp.Hojas.Contains(hoja)
    End Function

    ''' <summary>The sex the leaf has once loaded (bit 0 of the ACBS flags of the source of its Traits chain: NpcTemplateMaterializer
    ''' SexoEfectivo; a chain that asks a list stops at the last resolved link). The gender filter of the app compares it.</summary>
    Private Function SexoDeLaHoja(hoja As UInteger) As Boolean
        Dim n = _ctx.GetParsedNpc(hoja)
        If n Is Nothing Then Return False
        Dim r = NpcTemplateMaterializer.ResolverCadena(n, NPC_TemplateCategory.Traits, AddressOf _ctx.GetParsedNpc,
                                                       Function(b As NPC_TemplateCategory, fid As UInteger) 0UI, NpcTemplateHelpers.FirmaDeRecord(_ctx.PluginManager))
        Return NpcTemplateMaterializer.SexoEfectivo(n, r)
    End Function

    ''' <summary>Clon del state base. Es un clon MANUAL campo por campo: un campo nuevo de
    ''' <see cref="MainForm.NPCVisualState"/> que no se agregue acá se pierde SILENCIOSAMENTE en TODO render —
    ''' este clon es el que arma el state final de cada render (MainForm:5298, para sumarle el outfit), así que
    ''' lo que no se copie no llega al resolver de materiales por más bien que lo haya resuelto
    ''' <see cref="ResolveNPCBaseState"/>.
    ''' <para>MEDIDO así (log del app, NPC Aeri 0x0001360B, 2026-07-29): faltaba <c>SseHairColorRgb</c> y el
    ''' tinte absoluto de RaceMenu no llegaba nunca — al cargar un preset morado (0x30001C) el pelo se pintaba
    ''' con el CLFM del NPC (HairColor13BrightGrey = 90,95,105, que se ve casi blanco con el ×2). Sólo el
    ''' refresh live acertaba, porque muta <c>LastRenderedState</c> en sitio y no pasa por acá.</para>
    ''' <para>El MISMO bug se comía <c>ExplicitHeadTextureFormID</c> (arreglado en la misma tanda). Ese alimenta
    ''' la precedencia <b>FTST &gt; HDPT.TNAM &gt; DFTM</b> de ResolveTextureSet, y el efecto se reparte así:
    ''' <list type="bullet">
    ''' <item><b>FO4 — bug real y visible.</b> La rama FTST exige <c>Explicit &lt;&gt; 0</c> para pisar un TNAM
    '''   presente; con el campo en 0 ganaba el TNAM del head part, al revés de la ley validada byte-exacta
    '''   contra bakes del CK (NpcMaterialResolver:515-517, caso Mitch). El BAKE sí la cumplía —construye su
    '''   state con ApplyRaceFallbacks, FaceGenBuilder:299— así que esto era RENDER ≠ BAKE.
    '''   MEDIDO sobre Fallout4.esm: 715 NPC_ con FTST propio, de los cuales <b>422</b> tienen además una head
    '''   part Face con TNAM ≠ 0 — ésos son exactamente los que cambian (hacia el bake).</item>
    ''' <item><b>SSE — no-op de comportamiento.</b> Sus dos ramas (:549-552) resuelven al MISMO FormID:
    '''   <c>HeadTextureFormID</c> ya ES el FTST cuando el NPC tiene uno (ApplyRaceFallbacks sólo lo pisa con
    '''   DFTM si vale 0). Únicamente cambiaba la etiqueta del log.</item></list></para></summary>
    Friend Function CloneVisualState(state As MainForm.NPCVisualState) As MainForm.NPCVisualState
        ' ⛔ `BaseArmadaDesde` viaja con `RecordBase`: son la base y su FECHA. Un clon que se lleve la base sin la
        ' fecha le saca al consumidor la única forma de saber si está vencida (`MainForm.RecordEfectivoParaAutoria`
        ' compara esa instancia contra la de la sesión), y el cache volvería a mentir en silencio.
        Dim clone As New MainForm.NPCVisualState With {
            .FormID = state.FormID,
            .RootNpcFormID = state.RootNpcFormID,
            .TraitsSourceFormID = state.TraitsSourceFormID,
            .InventorySourceFormID = state.InventorySourceFormID,
            .ModelSourceFormID = state.ModelSourceFormID,
            .VariantLabel = state.VariantLabel,
            .RecordBase = state.RecordBase,
            .BaseArmadaDesde = state.BaseArmadaDesde,
            .BaseArmadaDesdeTerminal = state.BaseArmadaDesdeTerminal,
            .IsFemale = state.IsFemale,
            .AlturaDelEditorMin = state.AlturaDelEditorMin,
            .AlturaDelEditorMax = state.AlturaDelEditorMax,
            .AnimacionesDelOtroSexo = state.AnimacionesDelOtroSexo,
            .PalabrasClave = New List(Of UInteger)(state.PalabrasClave),
            .RaceFormID = state.RaceFormID,
            .SkinFormID = state.SkinFormID,
            .DefaultOutfitFormID = state.DefaultOutfitFormID,
            .SleepOutfitFormID = state.SleepOutfitFormID,
            .HeadTextureFormID = state.HeadTextureFormID,
            .ExplicitHeadTextureFormID = state.ExplicitHeadTextureFormID,
            .HeadDiffuseAlphaTest = state.HeadDiffuseAlphaTest,
            .HairColorFormID = state.HairColorFormID,
            .SseHairColorRgb = state.SseHairColorRgb,
            .FacialHairColorFormID = state.FacialHairColorFormID,
            .HasTextureLighting = state.HasTextureLighting,
            .TextureLightingColor = state.TextureLightingColor,
            .SkinToneOffset = SkinToneQnamOffset.CloneOrNothing(state.SkinToneOffset),
            .WeightThin = state.WeightThin,
            .WeightMuscular = state.WeightMuscular,
            .WeightFat = state.WeightFat
        }
        clone.HeadPartFormIDs.AddRange(state.HeadPartFormIDs)
        clone.LoadoutArmorFormIDs.AddRange(state.LoadoutArmorFormIDs)
        ' servoarmadura: the race the view uses and the stand's plates (an immutable realization)
        clone.RazaQueSeVe = state.RazaQueSeVe
        clone.PlacasDelMueble = state.PlacasDelMueble
        clone.ForcedItems = state.ForcedItems
        clone.AbilityVisuals = state.AbilityVisuals
        clone.PutOnByPieces = state.PutOnByPieces
        ' pre-S7 paso 6 (rv-84, rev6-13, rev6-36): the elections and the clothes' context, in depth (an Eleccion and a Contexto are immutable;
        ' the dictionaries are new, so two states never share one)
        For Each kv In state.ContextoLlkcDeRopa
            clone.ContextoLlkcDeRopa(kv.Key) = kv.Value
        Next
        clone.ObjectTemplateEleccion = state.ObjectTemplateEleccion
        For Each kv In state.HojasPorRanura
            clone.HojasPorRanura(kv.Key) = kv.Value
        Next
        clone.RanurasElegidasAMano.UnionWith(state.RanurasElegidasAMano)
        For Each kv In state.HojasPorLista
            clone.HojasPorLista(kv.Key) = kv.Value
        Next
        clone.ObjectTemplateContexto = state.ObjectTemplateContexto
        clone.ContextoDelGestoDeLista = state.ContextoDelGestoDeLista
        For Each kv In state.EleccionesDeRopa
            clone.EleccionesDeRopa(kv.Key) = kv.Value
        Next
        clone.NivelDeLista = state.NivelDeLista
        clone.Legendaria = state.Legendaria
        clone.Avisos.AddRange(state.Avisos)
        clone.ObjectTemplateCombinations.AddRange(state.ObjectTemplateCombinations)
        clone.HasObjectTemplate = state.HasObjectTemplate
        clone.AttachParentSlotFormIDs.AddRange(state.AttachParentSlotFormIDs)
        Return clone
    End Function

    ''' <param name="parseRace">Optional cached RACE parser (NpcRenderContext.ParseRaceCanonCached). Falls back to a
    ''' direct <c>Canon.CanonRecords.Race</c> when Nothing — keeps the offline bake path pure.</param>
    Friend Shared Sub ApplyRaceFallbacks(state As MainForm.NPCVisualState, traits As MainForm.TraitsState, pluginManager As PluginManager,
                                         Optional parseRace As Func(Of PluginRecord, Canon.IRace) = Nothing, Optional esPrenda As Func(Of UInteger, Boolean) = Nothing)
        AplicarFallbacksDeRazaCore(state, traits, pluginManager, parseRace, If(esPrenda, Function(f) EsArmoDelOrdenDeCarga(pluginManager, f)))
        ' ⛔⛔ LA LIMPIEZA DE LA LISTA DE PARTES, ADENTRO DE LA SEDE. Estaba escrita en el RENDER,
        ' una linea despues de la llamada, asi que los otros tres llamadores --el horneado, el preview de
        ' piel y la sonda-- se quedaban con la lista sucia. Medido por G16-d en su primera corrida valida:
        ' 147 NPC de Skyrim horneaban con una parte de cabeza REPETIDA que el preview no mostraba.
        ' ⛔ Va en un envoltorio y no al final del cuerpo porque el cuerpo tiene salidas tempranas: puesta
        ' adentro, tres caminos se la saltearian y el defecto volveria por la puerta de al lado.
        If state IsNot Nothing AndAlso state.HeadPartFormIDs IsNot Nothing Then
            state.HeadPartFormIDs = state.HeadPartFormIDs.Where(Function(id) id <> 0UI).Distinct().ToList()
        End If
    End Sub

    ''' <summary>THE SKIN AN ACTOR IS DRAWN WITH, both games: its own, and its race's when it has none or the one it names is not in the load order or is not an ARMO. The game leaves such a link at 0 when it
    ''' loads the record (Skyrim SE 0x1401DB940, called at 0x1403C1689; Fallout 4 0x140308210) and takes the race's when it puts the skin on (Skyrim SE 0x1403C541E..43C; Fallout 4 0x140654FD0..FE8). The record
    ''' keeps what it says. <paramref name="esPrenda"/>: the form is an ARMO, one being edited included. Gate: EstadoAbGate --notices [ntc-race-skin].</summary>
    Friend Shared Function PielOLaDeLaRaza(piel As UInteger, race As Canon.IRace, esPrenda As Func(Of UInteger, Boolean)) As UInteger
        Dim esta = piel <> 0UI AndAlso esPrenda(piel)
#If DEBUG Then
        ' EstadoAbGate --notices [ntc-race-skin]'s directed mutant: an NPC without a body, as before
        If NpcGateMutant.Activo("missing-skin-kept") Then esta = piel <> 0UI
#End If
        Return If(esta, piel, Canon.CanonInterpretacion.SkinDe(race))
    End Function

    Friend Shared Function EsArmoDelOrdenDeCarga(pluginManager As PluginManager, formID As UInteger) As Boolean
        Return String.Equals(pluginManager.GetRecord(formID)?.Header.Signature, "ARMO", StringComparison.Ordinal)
    End Function

    ''' <summary>An ARMO of the load order, or one being edited.</summary>
    Private Function EsUnaPrenda(formID As UInteger) As Boolean
        Return _ctx.GetParsedArmoCrudo(formID) IsNot Nothing
    End Function

    ''' <summary>The NPC names a skin that is not there (<see cref="PielOLaDeLaRaza"/>): a warning when its race has one, which is what is seen, and a fault when it has none. A race's that is not there either is
    ''' said by who collects it (NpcMeshCollector.CollectArmoCandidates).</summary>
    Private Sub AvisarDeLaPiel(pedida As UInteger, puesta As UInteger, warnings As List(Of ResolutionNotice))
        If pedida = 0UI OrElse pedida = puesta OrElse EsUnaPrenda(pedida) Then Return
        If puesta = 0UI Then
            warnings.AddOnce(ResolutionNotice.Fault($"Skin {pedida:X8} missing or not ARMO"))
        ElseIf EsUnaPrenda(puesta) Then
            warnings.AddOnce(ResolutionNotice.Warning($"Skin {pedida:X8} missing or not ARMO: the race's skin is used, as in the game"))
        End If
    End Sub

    Private Shared Sub AplicarFallbacksDeRazaCore(state As MainForm.NPCVisualState, traits As MainForm.TraitsState,
                                                  pluginManager As PluginManager,
                                                  parseRace As Func(Of PluginRecord, Canon.IRace), esPrenda As Func(Of UInteger, Boolean))
        If state Is Nothing OrElse state.RaceFormID = 0UI Then Return

        Dim raceRec = pluginManager.GetRecord(state.RaceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then
            ' No RACE record: all-Default MWGT can't be resolved → leave 0; explicit values pass through.
            state.WeightThin = traits.WeightThin.GetValueOrDefault(0.0F)
            state.WeightMuscular = traits.WeightMuscular.GetValueOrDefault(0.0F)
            state.WeightFat = traits.WeightFat.GetValueOrDefault(0.0F)
            Return
        End If

        Dim race = If(parseRace IsNot Nothing, parseRace(raceRec), Canon.CanonRecords.Race(raceRec, pluginManager))
        Dim raceFo4 = TryCast(race, Canon.RaceFO4)
        Dim raceSse = TryCast(race, Canon.RaceSSE)

        ' Materialize NPC.MWGT into final 3 floats. Substitution rule lives in ResolveBodyWeights.
        ' Done before the head/skin fallbacks so callers reading state.WeightX downstream always
        ' see resolved values.
        Dim resolvedWeights = NpcStateFactory.ResolveBodyWeights(traits, race, state.IsFemale)
        state.WeightThin = resolvedWeights.Thin
        state.WeightMuscular = resolvedWeights.Muscular
        state.WeightFat = resolvedWeights.Fat

        ' Por SkinDe y no por race.Skin a pelo: la misma ley la usa ahora el camino de ESCRITURA, y
        ' ahí la raza SÍ puede ser nula. Una sola versión, con guarda, para los dos.
        state.SkinFormID = PielOLaDeLaRaza(state.SkinFormID, race, esPrenda)

        ' FTST PROPIO del NPC (0 si no tiene), capturado ANTES del fallback DFTM de abajo. Acá
        ' state.HeadTextureFormID aún es el FTST del record; las líneas siguientes lo pisan con DFTM cuando es 0.
        ' Lo usa ResolveTextureSet para la precedencia FTST > HDPT.TNAM > DFTM (sin esto no se distingue FTST de DFTM).
        state.ExplicitHeadTextureFormID = state.HeadTextureFormID

        ' Head Part\HEAD y DFTM/DFTF: cada juego los declara con su propia colección (RaceFO4.Male/
        ' FemaleHeadParts + Male/FemaleDefaultFaceTexture; RaceSSE.HeadParts/HeadParts2 +
        ' MaleHeadDataDefaultFaceTextureMale/FemaleHeadDataDefaultFaceTextureFemale).
        ' DFTM/DFTF: SOLO el género propio — el motor NO cruza al otro género (RE 2026-07-16,
        ' AMBOS binarios byte-verificados): SSE runtime RegenerateHead 0x14043326B y FO4 CK
        ' resolver 0x140ED9C24 hacen UNA sola lectura race.faceRelatedData[GetSex(npc)]
        ' (SSE race+0x4A8+sex*8 → frd+0xA0; FO4 CK race+0xBA8+sex*8 → frd+0x10); si es null
        ' caen a HDPT.TNAM, jamás al DFT del otro sexo. El fallback cruzado que había acá
        ' pintaba SkinHeadFemaleNord (DFTF) en el maniquí masculino de ManakinRace (sin DFTM).
        ' Las dos leyes -que head parts trae la raza y cual es su textura de cara por defecto- viven
        ' cada una en UN solo lugar, que ya contempla los dos juegos con sus nombres propios. Aca
        ' estaban copiadas a mano: corregir alla dejaba esta copia vieja sin que nadie se enterara.
        Dim maleHeadParts As IEnumerable(Of UInteger) = Canon.CanonInterpretacion.HeadPartsDe(race, isFemale:=False)
        Dim femaleHeadParts As IEnumerable(Of UInteger) = Canon.CanonInterpretacion.HeadPartsDe(race, isFemale:=True)
        Dim maleDefaultFaceTexture = Canon.CanonInterpretacion.DefaultFaceTextureDe(race, isFemale:=False)
        Dim femaleDefaultFaceTexture = Canon.CanonInterpretacion.DefaultFaceTextureDe(race, isFemale:=True)

        If state.HeadPartFormIDs.Count = 0 Then
            If state.IsFemale Then
                state.HeadPartFormIDs.AddRange(femaleHeadParts)
                If state.HeadTextureFormID = 0UI Then state.HeadTextureFormID = femaleDefaultFaceTexture
            Else
                state.HeadPartFormIDs.AddRange(maleHeadParts)
                If state.HeadTextureFormID = 0UI Then state.HeadTextureFormID = maleDefaultFaceTexture
            End If
        ElseIf state.HeadTextureFormID = 0UI Then
            state.HeadTextureFormID = If(state.IsFemale, femaleDefaultFaceTexture, maleDefaultFaceTexture)
        End If

        ' HairColor fallback: when NPC.HCLF is absent (and the template chain didn't supply one
        ' either — Model/Animation traits already collapsed by ResolveModelAnimationStateFromNPC),
        ' the engine reads RACE.HCLF[gender] (Default Hair Colors). Mirror that here. Each gender
        ' slot can be NULL per the schema's allowed-value list for the field (NULL or CLFM).
        ' NOTA: el cross-gender fallback de acá NO está verificado contra el motor (el análogo de
        ' DefaultFaceTexture se RE-verificó 2026-07-16 y NO cruza género — ver arriba); se conserva
        ' pendiente de su propio RE porque nadie midió un síntoma en su contra.
        If state.HairColorFormID = 0UI Then
            Dim hclf = race.DefaultHairColors
            Dim maleHcl As UInteger = If(hclf.Count > 0, hclf(0).DefaultHairColor, 0UI)
            Dim femaleHcl As UInteger = If(hclf.Count > 1, hclf(1).DefaultHairColor, 0UI)
            Dim ownGender = If(state.IsFemale, femaleHcl, maleHcl)
            Dim otherGender = If(state.IsFemale, maleHcl, femaleHcl)
            state.HairColorFormID = If(ownGender <> 0UI, ownGender, otherGender)
        End If
    End Sub

    Friend Function ResolveSkeletonKey(state As MainForm.NPCVisualState, warnings As List(Of ResolutionNotice)) As String
        ' servoarmadura: the 3D skeleton (ANAM) is the race the view uses (0x140510340, re.md §4)
        Dim raza = NpcStateFactory.RazaDeLaVista(state)
        If raza = 0UI Then Return ""

        Dim raceRec = _ctx.PluginManager.GetRecord(raza)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return ""

        ' The library's one choice by sex (RaceSkeleton.Key, shadows v3 D8; the same result as the body it replaced: ParityGate
        ' race-skeleton-equivalence); the key and the warning stay here.
        Dim skeletonPath = RaceSkeleton.Key(_ctx.ParseRaceCanonCached(raceRec), state.IsFemale)

        Dim dictionaryKey = NameUtils.NormalizeDictionaryKeyWithMeshesPrefix(skeletonPath)
        If dictionaryKey = "" Then warnings.AddOnce(ResolutionNotice.Fault($"No skeleton path resolved for race {raza:X8}"))
        Return dictionaryKey
    End Function

    ''' <summary>The Traits state of the resolution in course: the chain walked with the leaf of each slot this resolution drew or kept
    ''' (<see cref="SortearRanuras"/>; pre-S7 paso 6d: the anchors are per slot, no terminal anchor).</summary>
    Friend Function ResolveTraitsStateFromNPC(formID As UInteger, warnings As List(Of ResolutionNotice)) As MainForm.TraitsState
        Dim npc = _ctx.GetParsedNpc(formID)
        If npc Is Nothing Then Return Nothing
        Dim fuente = FuenteDelRender(npc, NPC_TemplateCategory.Traits, warnings)
        Return NpcStateFactory.CreateOwnTraitsState(If(fuente, npc), _ctx.PluginManager)
    End Function

    Private Function ResolveInventoryStateFromNPC(formID As UInteger, warnings As List(Of ResolutionNotice)) As MainForm.InventoryState
        Dim npc = _ctx.GetParsedNpc(formID)
        If npc Is Nothing Then Return Nothing
        Dim fuente = FuenteDelRender(npc, NPC_TemplateCategory.Inventory, warnings)
        Return NpcStateFactory.CreateOwnInventoryState(If(fuente, npc))
    End Function

    ''' <summary>Skyrim SE: what the permanent abilities of <paramref name="npc"/> show on it (AbilityVisualsLaw): the spells and perks of the leaf of its Spell List slot - its live record, so what the session
    ''' edited is what is seen - and the spells of the race it is drawn with. What the view leaves out goes to <paramref name="warnings"/>.</summary>
    Private Function VisualesDeSusHabilidades(npc As NPC_Data, raza As UInteger, warnings As List(Of ResolutionNotice)) As IReadOnlyList(Of AbilityVisualsLaw.Visual)
        If JuegoDe(npc) <> LeveledListLaw.Juego.SkyrimSE Then Return Array.Empty(Of AbilityVisualsLaw.Visual)()
        Dim hoja = If(FuenteDelRender(npc, NPC_TemplateCategory.SpellList, warnings), npc).Record
        Dim recRaza = If(raza = 0UI, Nothing, _ctx.PluginManager.GetRecord(raza))
        Dim deLaRaza = If(recRaza Is Nothing OrElse recRaza.Header.Signature <> "RACE", Nothing, _ctx.ParseRaceCanonCached(recRaza))
        Dim hechizos = hoja.EfectosDeActor()
        If deLaRaza IsNot Nothing Then hechizos.AddRange(deLaRaza.ActorEffects.Select(Function(e) e.ActorEffect))
        Dim r = AbilityVisualsLaw.VisualsOf(_ctx.PluginManager, hechizos, hoja.Perks.Select(Function(p) p.Perk))
        If r.Any(Function(v) v.Conditional) Then warnings.AddOnce(ResolutionNotice.Warning("Conditional ability effect not drawn").OfEffects())
        If r.Where(Function(v) v.Shown).Select(Function(v) ActorEffectShader.FromRecord(v.Shader, _ctx.PluginManager)).Any(Function(x) x IsNot Nothing AndAlso x.KeepsParticles) Then
            warnings.AddOnce(ResolutionNotice.Info("Ability effect particles not drawn").OfEffects())
        End If
        Return r
    End Function

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (rev-10): abre una resolucion NUEVA (cache de hojas por LVLN vacia), como la abre
    ''' <see cref="ResolveNPCBaseState"/>. Un arnes que llama a `ResolveTraitsStateFromNPC` suelto hereda la cache de la
    ''' ultima resolucion del hilo.</summary>
    Friend Sub NuevaResolucionParaArnes()
        _lvlnPickCache = New Dictionary(Of UInteger, UInteger)()
        _hojasPorRanura = New Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))()
        _legendariaDeLaResolucion = 0UI
    End Sub
    ''' <summary>EstadoAbGate G18 (R11-aud09): the anchor of ONE slot for the resolution in course, the production's form since 6d
    ''' (LeveledLeafPin.HojasPorRanura -> _hojasPorRanura, read by ResolveSingleLeveledTemplate), for the fixtures that call the render's
    ''' private FuenteDelRender alone (before §3m they passed the terminal pins that 6d deleted).</summary>
    Friend Sub AnclarRanuraParaArnes(ranura As NPC_TemplateCategory, lista As UInteger, hoja As UInteger)
        If _hojasPorRanura Is Nothing Then _hojasPorRanura = New Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))()
        _hojasPorRanura(CInt(ranura)) = (lista, hoja)
    End Sub
#End If

    ''' <summary>⛔⛔ LA FUENTE DE UN BUCKET PARA EL RENDER, POR LA SEDE UNICA (punto 11).
    ''' <para>Aca habia un caminante RECURSIVO propio (`ResolveTraitsStateFromTemplateSource` +
    ''' `ResolveTemplateSourceRecord`) con su propia regla de lista y de puntero muerto, uno de los cinco que
    ''' contestaban distinto para la misma cadena. Ahora la cadena la camina
    ''' `NpcTemplateMaterializer.ResolverCadena` -- con la ley de FO4 del bucket anterior adentro-- y el render
    ''' solo aporta QUE HOJA elige de cada lista: la de siempre (`ResolveSingleLeveledTemplate`: la cacheada de
    ''' esta resolucion, la anclada, o el sorteo, que NO se toca por decision del usuario).</para>
    ''' <para>Devuelve Nothing cuando el NPC no hereda el bucket o la cadena no resuelve (en ese caso con el
    ''' mismo aviso de antes): el llamador dibuja el record propio, igual que antes.</para></summary>
    Private Function FuenteDelRender(npc As NPC_Data, category As NPC_TemplateCategory,
                                     warnings As List(Of ResolutionNotice)) As NPC_Data
        If Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, category) Then Return Nothing
        ' ⛔ RONDA 4 (rev-10): la politica de hoja es POR BUCKET. El pedido para la lista de un bucket ANTERIOR (FO4, punto 8)
        ' usa el ancla y el rotulo de ESE bucket; la cache por LVLN (`_lvlnPickCache`) es la misma para todos, como en el
        ' motor (`0x140309E4E`). Antes la lista de Inventory se anclaba con la hoja de Traits y los avisos decian "Traits".
        Dim deLaCadena As New List(Of ResolutionNotice)
        Dim hojaDe As Func(Of NPC_TemplateCategory, UInteger, UInteger) =
            Function(bucket As NPC_TemplateCategory, fid As UInteger) As UInteger
                Dim nombre = bucket.ToString()
                Dim rec = _ctx.PluginManager.GetRecord(fid)
                If rec Is Nothing Then
                    deLaCadena.AddOnce(ResolutionNotice.Fault($"Missing {nombre} template source {fid:X8}"))
                    Return 0UI
                End If
                If rec.Header.Signature = "LVLN" Then
                    Return ResolveSingleLeveledTemplate(rec, deLaCadena, bucket, npc)
                End If
                deLaCadena.AddOnce(ResolutionNotice.Fault($"Unsupported {nombre} template source {rec.Header.Signature} [{fid:X8}]"))
                Return 0UI
            End Function
        ' ⛔ El render conserva SU hoja (cacheada / anclada / sorteo: el sorteo NO se toca por decision del usuario);
        ' la firma separa lista de ilegible para la ley FO4 del bucket anterior (8-acotado).
        ' pre-S7 paso 6c (P-LTPT): with the legendary chosen the root's template is the LTPT (0x140309DD8..DE0); the copy still looks at
        ' the root's bits (0x140309730, 0x140658282: the guard above)
        Dim r = NpcTemplateMaterializer.ResolverCadena(npc, category, AddressOf _ctx.GetParsedNpc, hojaDe,
                                                       NpcTemplateHelpers.FirmaDeRecord(_ctx.PluginManager),
                                                       plantillaDeLaRaiz:=_legendariaDeLaResolucion)
        warnings.AddOnce(deLaCadena)
        If r.Source IsNot Nothing Then Return r.Source
        ' when the chain already said why (a source missing, a list that gives no actor), that notice is the one
        If deLaCadena.Count = 0 Then warnings.AddOnce(ResolutionNotice.Fault($"{category} template unresolved for {NpcManagerFormat.DescribeNpc(npc)}"))
        Return Nothing
    End Function

    ' NOTE: the former Model/Animation bucket (ResolveModelAnimationStateFromNPC + its template-source
    ' helper + ModelAnimationState/CreateOwnModelAnimationState) was removed: the only data it ever
    ' carried was the NPC ObjectTemplate (OBTE/OBTS), which is inherited via Use Traits — not Use
    ' Model/Animation — so it now rides the Traits chain (ResolveTraitsStateFromNPC). Measured across
    ' all 4365 load-order NPC_: 225 fixes, 0 regressions (GutsyTemplateProbe).

    ' ⛔ Aca vivian `ResolveTraitsStateFromTemplateSource`, `ResolveInventoryStateFromTemplateSource` y
    ' `ResolveTemplateSourceRecord`: el caminante recursivo propio del render. Se fueron a la sede unica
    ' (`FuenteDelRender` -> `NpcTemplateMaterializer.ResolverCadena`). La hoja de Inventory sigue viajando
    ' aparte de la de Traits (181 NPC de FO4 y 281 de SSE cambiaban de atuendo cuando no viajaba).

    ''' <summary>pre-S7 paso 6b: the gesture of section 2 (the tree's leveled-list node, <c>MainForm.LoadLVLNOnDemandAsync</c>): ONE
    ''' calculation of the list with the law at the session's «List level» (the sonda's desde_lista, sonda6.py:446-451). FO4 without a leaf:
    ''' the default object (0x140309F2E); SSE: 0, «no actor». The path and the epic keyword are the context the NPC's combination is elected
    ''' with (<see cref="ResolveNPCBaseState"/>'s <c>gesto</c>).
    ''' <para>The app's gender filter stays OVER the law here too (decided by the user on 4-dic, §2.10.4: the law gives the possible leaves,
    ''' the filter chooses among them; none left: a notice and the law's roll), as it did before 6b for this gesture.</para></summary>
    Friend Function SortearListaDelArbol(lvln As Canon.ILvln) As GestoDeLista
        Dim juego = LeveledListLaw.JuegoDe(lvln)
        Dim nivel = NivelDeLaSesion
        Dim ley = LeyDeListas(juego, nivel)
        Dim gen = Generador
        Dim pm = _ctx.PluginManager
        Dim avisos As New List(Of ResolutionNotice)
        Dim hoja As UInteger
        Dim rodado As ObjectTemplateSelectorLaw.Contexto = Nothing
        SyncLock gen.Bloque
            hoja = HojaFiltradaPorGenero(ley, lvln.FormID, nivel, gen, avisos)
            If hoja = 0UI Then
                Dim r = ley.Sortear(lvln.FormID, gen)
                hoja = r.Hoja : rodado = r.Contexto
                avisos.AddOnce(r.Avisos)   ' rev6-44 / rev6-56 (decisiones_usuario.md:152; revisor implementacion_paso6_r1.md:328)
            End If
        End SyncLock
        If hoja = 0UI Then Return GestoSinHoja(lvln, juego, nivel, avisos)
        ' rev6-37: the roll's own context; a filtered leaf, its first depth-first path without epic (ContextoDeLaHoja, the one seat)
        Return New GestoDeLista(hoja, ContextoDeLaHoja(juego, lvln.FormID, hoja, 0UI, nivel, rodado), avisos)
    End Function

    ''' <summary>The section-2 gesture when the list gives nothing (rv-88 / P-LVLN, propuesta §2.10.4): FO4 the default object with its
    ''' notice, SSE no actor (the reference is deleted: 0x1401DCBA0 -> 0x1401DCEE0) with its notice. The one seat of the law's empty roll
    ''' (<see cref="SortearListaDelArbol"/>) and of the chosen «(nothing: ...)» / «(no actor)» entry (<see cref="GestoDeLaHojaElegida"/>).</summary>
    Private Function GestoSinHoja(lvln As Canon.ILvln, juego As LeveledListLaw.Juego, nivel As Integer, avisos As List(Of ResolutionNotice)) As GestoDeLista
        Dim porDefecto = LeveledListLaw.HojaPorDefecto(_ctx.PluginManager, juego)
        If porDefecto = 0UI Then
            AgregarAviso(avisos, $"{EditorIdDe(lvln.FormID)} spawns no actor at list level {nivel} (the game deletes the reference).")
        Else
            AgregarAviso(avisos, $"{EditorIdDe(lvln.FormID)} gives nothing at list level {nivel}; the game spawns its fallback actor ({EditorIdDe(porDefecto)}).")
        End If
        Return New GestoDeLista(porDefecto, ObjectTemplateSelectorLaw.Contexto.Vacio, avisos)
    End Function

    ''' <summary>pre-S7 paso 6e: the gesture of section 2 with the leaf CHOSEN in «Variant» (propuesta §2.10.4 «Una LVLN elegida en la
    ''' sección 2 del árbol: el desplegable lista las hojas de esa lista»): an NPC entry (a leaf that can come out or a marked one) with
    ''' the context of its first depth-first path at the session's level (<see cref="ContextoDeLaHoja"/>, the seat of an anchored leaf);
    ''' the «(nothing: ...)» / «(no actor)» entry, what the law's empty roll gives (<see cref="GestoSinHoja"/>).</summary>
    Friend Function GestoDeLaHojaElegida(lvln As Canon.ILvln, opcion As OpcionDeVariant) As GestoDeLista
        Dim juego = LeveledListLaw.JuegoDe(lvln)
        Dim nivel = NivelDeLaSesion
        If opcion.Tipo = TipoDeVariant.SinHoja Then Return GestoSinHoja(lvln, juego, nivel, New List(Of ResolutionNotice))
        Return New GestoDeLista(opcion.Hoja, ContextoDeLaHoja(juego, lvln.FormID, opcion.Hoja, 0UI, nivel, Nothing), Array.Empty(Of ResolutionNotice)())
    End Function

    ''' <summary>The draw of the section-2 gesture: the leaf, the selector's context of its roll (it wins over the leaf's own slot 0,
    ''' sonda6.py:505) and the notices.</summary>
    Friend NotInheritable Class GestoDeLista
        Public ReadOnly Hoja As UInteger
        Public ReadOnly Contexto As ObjectTemplateSelectorLaw.Contexto
        Public ReadOnly Avisos As IReadOnlyList(Of ResolutionNotice)
        Public Sub New(hoja As UInteger, contexto As ObjectTemplateSelectorLaw.Contexto, avisos As IReadOnlyList(Of ResolutionNotice))
            Me.Hoja = hoja : Me.Contexto = contexto : Me.Avisos = avisos
        End Sub
    End Class

    ''' <summary>The app's gender filter over the law (§2.10.4; sonda6.py:477-485): with the combo on Male / Female, Ent(count) over the
    ''' leaves of HojasPosibles(list) of that sex, in its order; 0 if the filter is off, or none is left (then a notice, unless the mutant
    ''' <c>filtro-silencioso</c>). The caller holds the generator's block.</summary>
    Private Function HojaFiltradaPorGenero(ley As LeveledListLaw, lista As UInteger, nivel As Integer, gen As GeneradorDelJuego,
                                           avisos As List(Of ResolutionNotice)) As UInteger
        If _genderFilter Is Nothing Then Return 0UI
        Dim modo = _genderFilter()
        If modo = MainForm.GenderFilterMode.Random Then Return 0UI
        Dim quiereMujer = modo = MainForm.GenderFilterMode.Female
        Dim fil = ley.HojasPosibles(lista).Hojas.Where(Function(h) SexoDeLaHoja(h) = quiereMujer).ToList()
        If fil.Count > 0 Then Return fil(gen.Ent(fil.Count))
#If DEBUG Then
        ' mutant filtro-silencioso ([filtro-genero]): no leaf of that sex and no notice
        If NpcGateMutant.Activo("filtro-silencioso") Then Return 0UI
#End If
        ' propuesta §2.10.4: «No female NPC can come out of <EDID> at list level <N>; showing the leveled list result instead.»
        AgregarAviso(avisos, $"No {If(quiereMujer, "female", "male")} NPC can come out of {EditorIdDe(lista)} at list level {nivel}; showing the leveled list result instead.")
        Return 0UI
    End Function

    ''' <summary>§3r (rev6-26): where a resolution's answer for «which leaf of list L for slot S» came from.</summary>
    Friend Enum OrigenDeLaHoja
        Ninguno
        Ranura
        Mapa
    End Enum

    ''' <summary>§3r (rev6-26, revisor\implementacion_paso6_r1.md): THE ONE ORDER in which a resolution answers «which leaf of list
    ''' <paramref name="lista"/> for slot <paramref name="ranura"/>»: the slot's leaf if that slot drew this list (<see cref="SortearRanuras"/>,
    ''' the 13-slot order; with «Calc For Each Template» one roll per slot, 0x140309E33..E44 / 0x140309F35..F44), else the map's leaf for the
    ''' list (a list another slot drew, or one asked deeper in a leaf's own chain and drawn once: the engine keeps one leaf per list for the
    ''' spawn, 0x140309E4E). Read by the render while it walks (<see cref="ResolveSingleLeveledTemplate"/>, over the resolution in course)
    ''' and by the app over the published state (<c>MainForm.ResolveLvlnPick_Friend</c>, NPCVisualState.HojasPorRanura / HojasPorLista).
    ''' A leaf 0 is a valid answer («no actor»): the origin says whether there was one.</summary>
    Friend Shared Function HojaDeLaResolucion(hojasPorRanura As IReadOnlyDictionary(Of Integer, (Lista As UInteger, Hoja As UInteger)),
                                              hojasPorLista As IReadOnlyDictionary(Of UInteger, UInteger),
                                              ranura As NPC_TemplateCategory, lista As UInteger, ByRef hoja As UInteger) As OrigenDeLaHoja
        hoja = 0UI
        Dim deLaRanura As (Lista As UInteger, Hoja As UInteger)
        If hojasPorRanura IsNot Nothing AndAlso hojasPorRanura.TryGetValue(CInt(ranura), deLaRanura) AndAlso deLaRanura.Lista = lista Then
            hoja = deLaRanura.Hoja
            Return OrigenDeLaHoja.Ranura
        End If
        If hojasPorLista IsNot Nothing AndAlso hojasPorLista.TryGetValue(lista, hoja) Then Return OrigenDeLaHoja.Mapa
        hoja = 0UI
        Return OrigenDeLaHoja.Ninguno
    End Function

    ''' <summary>The leaf a chain gets for a list (<see cref="FuenteDelRender"/>). pre-S7 paso 6b: the leaf of the slot
    ''' <paramref name="ranura"/> if that slot's list is this one (<see cref="SortearRanuras"/> drew it, in the 13-slot order); else the
    ''' leaf this resolution already has for the list (a list another slot drew, the engine's map); else - a list asked deeper in a leaf's
    ''' own chain, which no slot of the root draws - ONE calculation of the law, kept for the resolution (the engine's map).</summary>
    Private Function ResolveSingleLeveledTemplate(lvlnRec As PluginRecord, warnings As List(Of ResolutionNotice),
                                                  ranura As NPC_TemplateCategory,
                                                  raiz As NPC_Data) As UInteger
        Dim lvlnFormID = lvlnRec.Header.FormID
        Dim yaElegida As UInteger
        Select Case HojaDeLaResolucion(_hojasPorRanura, _lvlnPickCache, ranura, lvlnFormID, yaElegida)
            Case OrigenDeLaHoja.Ranura, OrigenDeLaHoja.Mapa
                ' as in the game (SortearRanuras)
                If yaElegida = 0UI Then warnings.AddOnce(ResolutionNotice.Info($"Leveled template {NpcManagerFormat.DescribeRecord(lvlnRec)} gives no actor"))
                Return yaElegida
        End Select
        Dim picked As UInteger
        Dim juego = If(raiz IsNot Nothing AndAlso raiz.Record IsNot Nothing, JuegoDe(raiz), LeveledListLaw.Juego.Fallout4)
        Dim gen = Generador
        Dim sorteo As LeveledListLaw.Resultado
        SyncLock gen.Bloque
            sorteo = LeyDeListas(juego, NivelDeLaSesion).Sortear(lvlnFormID, gen)
        End SyncLock
        picked = sorteo.Hoja
        warnings.AddOnce(sorteo.Avisos)                                    ' rev6-44 / rev6-56 (decisiones_usuario.md:152; revisor implementacion_paso6_r1.md:328)
        If picked = 0UI Then picked = LeveledListLaw.HojaPorDefecto(_ctx.PluginManager, juego)
        If picked = 0UI Then
            warnings.AddOnce(ResolutionNotice.Fault($"Leveled template {NpcManagerFormat.DescribeRecord(lvlnRec)} has no usable entries"))
            Return 0UI
        End If
        If _lvlnPickCache IsNot Nothing Then _lvlnPickCache(lvlnFormID) = picked
        Return picked
    End Function

    ''' <summary>The path of leveled lists from <paramref name="lista"/> to the FIRST appearance of <paramref name="hoja"/> in a depth-first walk
    ''' of the entries in the file's order (the outermost first): the lists whose LLKC the calculation adds to the context
    ''' (0x140319310 -> 0x140316CD0). Empty if the leaf is not under the list.</summary>
    Private Function CaminoHasta(lista As UInteger, hoja As UInteger, vistas As HashSet(Of UInteger)) As List(Of UInteger)
        Return NpcTemplateHelpers.CaminoHasta(lista, hoja, _ctx.PluginManager, AddressOf LvlnCacheado, vistas)
    End Function

    ''' <summary>pre-S7 paso 6e: the lists the slots of <paramref name="npc"/> ask with its own template (no legendary): slot -> list, every
    ''' slot with the template bit whose chain ends in a list (<see cref="ListaDeRanura"/>, the one seat of the chain), in order 0..12. The
    ''' bar's «Variant» / «Outfit variant» / «Slot» are built on them (propuesta §2.10.4 «Su forma (rv-97)»; P6e-1).</summary>
    Friend Function ListasDeLasRanuras(npc As NPC_Data) As SortedDictionary(Of Integer, UInteger)
        Dim d As New SortedDictionary(Of Integer, UInteger)
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return d
        For c = 0 To 12
            Dim cat = CType(c, NPC_TemplateCategory)
            If Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, cat) Then Continue For
            Dim lista = ListaDeRanura(npc, cat)
            If lista <> 0UI Then d(c) = lista
        Next
        Return d
    End Function

    ''' <summary>pre-S7 paso 6e (P-LTPT, propuesta §2.10.4: «para todo NPC cuya base tiene plantilla nivelada (TPLT o alguna TPTA; compuertas
    ''' 0x140309B62..C13) y LTPT y LTPC (0x140309CAD..CB9), salvo que la LTPC sea un global constante con valor 0 o menos», rv-105;
    ''' transcribed from rv31fo4\rv77_legendaria.py:47-58): the LTPT the «[legendary]» entry offers, or 0. The leveled template: the TPLT is
    ''' an LVLN, or some slot's chain ends in one (with the bit, <see cref="ListaDeRanura"/>; without it, its TPTA pointer is an LVLN).
    ''' The LTPC has to be a GLOB of the load order; a Constant one (flag 0x40) keeps its plugin value, and with 0 or less the roll never
    ''' gives it. FO4 only.</summary>
    Friend Function LegendariaOfrecida(npc As NPC_Data) As UInteger
        Return LegendariaOfrecida(npc, Nothing)
    End Function

    ''' <summary>See <see cref="LegendariaOfrecida(NPC_Data)"/>; <paramref name="propias"/> = <see cref="ListasDeLasRanuras"/> of
    ''' <paramref name="npc"/> when the caller already has them (Nothing: walked here, only if the LTPT / LTPC gates pass).</summary>
    Private Function LegendariaOfrecida(npc As NPC_Data, propias As IDictionary(Of Integer, UInteger)) As UInteger
        Dim fo4 = TryCast(npc?.Record, Canon.NpcFO4)
        If fo4 Is Nothing OrElse Not fo4.LegendaryTemplatePresente OrElse fo4.LegendaryTemplate = 0UI Then Return 0UI
        Dim pm = _ctx.PluginManager
        If pm.GetRecord(fo4.LegendaryTemplate) Is Nothing Then Return 0UI
        If Not fo4.LegendaryChancePresente Then Return 0UI
        Dim ltpc = pm.GetRecord(fo4.LegendaryChance)
        If ltpc Is Nothing OrElse ltpc.Header.Signature <> "GLOB" Then Return 0UI
        If (ltpc.Header.Flags And &H40UI) <> 0UI Then
            Dim v = AjustesDelJuego.ValorDeGlobal(pm, fo4.LegendaryChance)
            If Not v.HasValue OrElse v.Value <= 0.0F Then Return 0UI
        End If
        Dim firma = NpcTemplateHelpers.FirmaDeRecord(pm)
        Dim nivelada = NpcTemplateHelpers.PunteroPropioEsLvln(npc, Nothing, firma)
        ' a slot with the bit: its chain ends in a list (rev6e-09: the one seat of «slot -> list», ListasDeLasRanuras); without it: its
        ' TPTA pointer is an LVLN
        If Not nivelada Then nivelada = If(propias, ListasDeLasRanuras(npc)).Count > 0
        For c = 0 To 12
            If nivelada Then Exit For
            Dim cat = CType(c, NPC_TemplateCategory)
            If NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, cat) Then Continue For
            nivelada = NpcTemplateHelpers.PunteroPropioEsLvln(npc, cat, firma)
        Next
        Return If(nivelada, fo4.LegendaryTemplate, 0UI)
    End Function

    ''' <summary>pre-S7 paso 6e (propuesta §2.10.4 «Cada desplegable lista sus hojas»): the entries of the dropdown of <paramref name="lista"/>
    ''' at the session's «List level», in this order: the leaves of HojasPosibles in the file's order with the tree's label
    ''' (<paramref name="etiqueta"/>, EtiquetaDeNpc); the marked ones (HojasConOtroValorDeGlobal) with « [after quest]»; FO4, the
    ''' «[legendary]» variant when <paramref name="legendaria"/> is not 0 (the Traits dropdown, <see cref="LegendariaOfrecida"/>); the «no
    ''' leaf» entry only if the list can give nothing with the plugin's values (rv-97 / rv-101: never marked): FO4 «(nothing: &lt;fallback
    ''' EDID&gt;)» (its leaf is the default object), else «(no actor)» (leaf 0).</summary>
    ''' <summary>The label's two parts of the legendary template (12-dic): its EDID as the name, its FormID as what identifies it.</summary>
    Private Function PartesDeLaLegendaria(legendaria As UInteger) As (Nombre As String, Detalle As String)
        Return (EditorIdDe(legendaria), $"({legendaria:X8})")
    End Function

    Friend Function OpcionesDeLista(juego As LeveledListLaw.Juego, lista As UInteger, legendaria As UInteger,
                                    etiqueta As Func(Of UInteger, (Nombre As String, Detalle As String))) As List(Of OpcionDeVariant)
        Dim ley = LeyDeListas(juego, NivelDeLaSesion)
        Dim hp = ley.HojasPosibles(lista)
        Dim out As New List(Of OpcionDeVariant)
        For Each h In hp.Hojas : out.Add(New OpcionDeVariant(TipoDeVariant.Hoja, h, etiqueta(h))) : Next
        For Each h In ley.HojasConOtroValorDeGlobal(lista) : out.Add(New OpcionDeVariant(TipoDeVariant.Marcada, h, etiqueta(h), "[after quest]")) : Next
        If legendaria <> 0UI Then out.Add(New OpcionDeVariant(TipoDeVariant.Legendaria, legendaria, PartesDeLaLegendaria(legendaria), "[legendary]"))
        If hp.PuedeVacio Then
            Dim porDefecto = LeveledListLaw.HojaPorDefecto(_ctx.PluginManager, juego)
            out.Add(New OpcionDeVariant(TipoDeVariant.SinHoja, porDefecto,
                                        (If(juego = LeveledListLaw.Juego.Fallout4 AndAlso porDefecto <> 0UI, $"(nothing: {EditorIdDe(porDefecto)})", "(no actor)"), "")))
        End If
        Return out
    End Function

    ''' <summary>pre-S7 paso 6e: the bar's «Slot» / «Variant» / «Outfit variant» for the published state <paramref name="estado"/> of
    ''' <paramref name="npc"/> (propuesta §2.10.4 «Su forma (rv-97)»; user decision P6e-1 of 11-dic, pre_s7\decisiones_usuario.md:161).
    ''' <list type="bullet">
    ''' <item>«Calc For Each Template» (<see cref="CalculaCadaRanura"/>): «Slot» lists the slots that draw a list (the state's
    ''' HojasPorRanura) and ONE «Variant» lists the leaves of the chosen slot (<paramref name="ranuraElegida"/>, else the first); no
    ''' «Outfit variant» (Inventory is a slot of the selector).</item>
    ''' <item>Else (rv-100): «Variant» for the Traits slot's list; «Outfit variant» for the Inventory slot's list only if it is another list
    ''' (one list, one roll: one «Variant» governs both; only Inventory through a list: only «Outfit variant»).</item></list>
    ''' The dropdown that carries «[legendary]» (<see cref="LegendariaOfrecida"/>) lists the root's own list of its slot
    ''' (<see cref="ListasDeLasRanuras"/>); any other, the list the state's slot draws (with the legendary chosen, the LTPT's chain's). Which
    ''' one carries it (user decision P6e-2 of 11-dic, pre_s7\decisiones_usuario.md:163): the Traits dropdown; if the root's own slot 0
    ''' draws no list, the dropdown that exists («Calc For Each Template»: the «Variant» of each slot the ROOT draws a list in - rev6e-05: a
    ''' slot only the LTPT's chain draws lists that list and keeps the legendary, its leaf is chosen WITH it; else «Outfit variant» when the
    ''' root's own slot 8 draws a list); if none, a «Variant» with only «(base)» and «[legendary]» (<see cref="SoloLegendaria"/>: no list is
    ''' made up for a slot the NPC does not draw).</summary>
    Friend Function ModeloDeVariant(estado As MainForm.NPCVisualState, npc As NPC_Data, ranuraElegida As Integer,
                                    etiqueta As Func(Of UInteger, (Nombre As String, Detalle As String))) As ModeloDeVariant
        Dim m As New ModeloDeVariant With {.RaizFormID = If(npc Is Nothing, 0UI, npc.FormID)}
        If estado Is Nothing OrElse npc Is Nothing OrElse npc.Record Is Nothing Then Return m
        Dim juego = JuegoDe(npc)
        Dim propias = ListasDeLasRanuras(npc)
        Dim legendaria = LegendariaOfrecida(npc, propias)
        m.CalcEach = CalculaCadaRanura(npc)
        Dim conTraits = propias.ContainsKey(0)
#If DEBUG Then
        ' P6e-2 (check [ltpt] «without a Traits dropdown»): mutant legendaria-solo-en-traits - «[legendary]» only in the Traits dropdown, as
        ' before the decision (the NPC_ whose own slot 0 draws no list lose it)
        If NpcGateMutant.Activo("legendaria-solo-en-traits") AndAlso Not conTraits Then legendaria = 0UI
#End If
        ' the dropdown that carries «[legendary]» (P6e-2) is fixed by what the NPC declares (its own lists), not by the state on screen, so
        ' choosing it and going back happen in the same dropdown
        Dim hayPortador = conTraits
        If m.CalcEach Then
            ' the slots the state draws and, while the legendary is offered without a Traits dropdown, the root's own ones (P6e-2: each of them
            ' carries «[legendary]», so going back from the legendary happens in the same «Slot»; rev6e-05)
            Dim portadoras As IEnumerable(Of Integer) = If(legendaria <> 0UI AndAlso Not conTraits, propias.Keys, Enumerable.Empty(Of Integer)())
            m.Ranuras = estado.HojasPorRanura.Keys.Union(portadoras).OrderBy(Function(c) c).ToList()
            If m.Ranuras.Count > 0 Then
                Dim r = If(m.Ranuras.Contains(ranuraElegida), ranuraElegida, m.Ranuras(0))
                ' the dropdown of slot r carries «[legendary]» only on a slot the ROOT draws a list in (rev6e-05: a slot only the LTPT's chain
                ' draws lists the LTPT's list without it)
                Dim lleva = legendaria <> 0UI AndAlso propias.ContainsKey(r) AndAlso (r = 0 OrElse Not conTraits)
#If DEBUG Then
                ' mutant ltpt-en-ranura-ajena (rev6e-05; EstadoAbGate --variant [variant-calc-each] on the synthetic p6vCalcEachLeg): as before
                ' rev6e-05, a slot only the LTPT's chain draws carries «[legendary]» too, and choosing its leaf leaves the legendary
                If NpcGateMutant.Activo("ltpt-en-ranura-ajena") Then lleva = legendaria <> 0UI AndAlso (r = 0 OrElse Not conTraits)
#End If
                m.Principal = Desplegable(estado, r, propias, If(lleva, legendaria, 0UI), juego, etiqueta)
                hayPortador = hayPortador OrElse propias.Count > 0
            End If
        Else
            If conTraits Then m.Principal = Desplegable(estado, 0, propias, legendaria, juego, etiqueta)
            Dim r0 As (Lista As UInteger, Hoja As UInteger), r8 As (Lista As UInteger, Hoja As UInteger)
            Dim con0 = estado.HojasPorRanura.TryGetValue(0, r0)
            Dim llevaOutfit = Not conTraits AndAlso legendaria <> 0UI AndAlso propias.ContainsKey(8)
            If llevaOutfit OrElse (estado.HojasPorRanura.TryGetValue(8, r8) AndAlso (Not con0 OrElse r8.Lista <> r0.Lista)) Then
                m.OutfitVariant = Desplegable(estado, 8, propias, If(llevaOutfit, legendaria, 0UI), juego, etiqueta)
            End If
            hayPortador = hayPortador OrElse llevaOutfit
        End If
        If legendaria <> 0UI AndAlso Not hayPortador Then m.Principal = SoloLegendaria(estado, legendaria)
        Return m
    End Function

    ''' <summary>The bar's «Variant» for a leveled list of section 2 (propuesta §2.10.4 «Una LVLN elegida en la sección 2 del árbol: el
    ''' desplegable lista las hojas de esa lista»), with <paramref name="hojaMostrada"/> (the gesture's leaf: the default object or 0 for
    ''' «no leaf») chosen by the one rule of the entry on screen (<see cref="EntradaEnPantalla"/>; rev6e-09).</summary>
    Friend Function ModeloDeVariantDeLista(lvln As Canon.ILvln, hojaMostrada As UInteger, etiqueta As Func(Of UInteger, (Nombre As String, Detalle As String))) As ModeloDeVariant
        Dim juego = LeveledListLaw.JuegoDe(lvln)
        Dim ops = OpcionesDeLista(juego, lvln.FormID, 0UI, etiqueta)
        Return New ModeloDeVariant With {.Lvln = lvln, .Principal = New DesplegableDeVariant(-1, lvln.FormID, ops,
                                                                                          EntradaEnPantalla(ops, juego, lvln.FormID, hojaMostrada),
                                                                                          $"Leveled list: {EditorIdDe(lvln.FormID)}")}
    End Function

    ''' <summary>rev6e-09: THE ONE RULE of «which entry of <paramref name="ops"/> (the entries of <paramref name="lista"/>,
    ''' <see cref="OpcionesDeLista"/>) is the leaf <paramref name="hoja"/> on screen»: the «(nothing: ...)» / «(no actor)» entry when the leaf
    ''' is that entry (<see cref="EsLaEntradaSinHoja"/>, the same reading <see cref="PuedeSalirAnclada"/> makes of an anchored leaf), else
    ''' the leaf's own entry (a leaf that can come out or a marked one); -1 if none. A slot's dropdown (<see cref="Desplegable"/>) and the
    ''' section-2 list's (<see cref="ModeloDeVariantDeLista"/>) read it.</summary>
    Private Function EntradaEnPantalla(ops As List(Of OpcionDeVariant), juego As LeveledListLaw.Juego, lista As UInteger, hoja As UInteger) As Integer
        Dim hp = LeyDeListas(juego, NivelDeLaSesion).HojasPosibles(lista)
        Dim sinHoja = EsLaEntradaSinHoja(hp, hoja, LeveledListLaw.HojaPorDefecto(_ctx.PluginManager, juego))
        Return ops.FindIndex(Function(o) If(sinHoja, o.Tipo = TipoDeVariant.SinHoja,
                                            (o.Tipo = TipoDeVariant.Hoja OrElse o.Tipo = TipoDeVariant.Marcada) AndAlso o.Hoja = hoja))
    End Function

    ''' <summary>The dropdown of slot <paramref name="r"/> (see <see cref="ModeloDeVariant"/>): its list (the root's own one for slot 0 and for
    ''' the dropdown that carries «[legendary]», <paramref name="legendaria"/> not 0; else the state's), its entries
    ''' (<see cref="OpcionesDeLista"/>), the one on screen (the legendary if chosen, in the dropdown that carries it; else the state's leaf
    ''' of the slot when it drew this list) and the tooltip «Leveled list: &lt;EDID&gt; (&lt;slot&gt;)».</summary>
    Private Function Desplegable(estado As MainForm.NPCVisualState, r As Integer, propias As IDictionary(Of Integer, UInteger), legendaria As UInteger,
                                 juego As LeveledListLaw.Juego, etiqueta As Func(Of UInteger, (Nombre As String, Detalle As String))) As DesplegableDeVariant
        Dim deLaRanura As (Lista As UInteger, Hoja As UInteger)
        Dim conHoja = estado.HojasPorRanura.TryGetValue(r, deLaRanura)
        Dim lista = If((r = 0 OrElse legendaria <> 0UI) AndAlso propias.ContainsKey(r), propias(r), deLaRanura.Lista)
        Dim ops = OpcionesDeLista(juego, lista, legendaria, etiqueta)
        Dim elegida = -1
        If legendaria <> 0UI AndAlso estado.Legendaria <> 0UI Then
            elegida = ops.FindIndex(Function(o) o.Tipo = TipoDeVariant.Legendaria)
        ElseIf conHoja AndAlso deLaRanura.Lista = lista Then
            elegida = EntradaEnPantalla(ops, juego, lista, deLaRanura.Hoja)
        End If
        Return New DesplegableDeVariant(r, lista, ops, elegida, $"Leveled list: {EditorIdDe(lista)} ({NombreDeRanura(r)})")
    End Function

    ''' <summary>User decision P6e-2 of 11-dic (pre_s7\decisiones_usuario.md:163): the «Variant» of an NPC the law offers «[legendary]» to
    ''' (<see cref="LegendariaOfrecida"/>) when no dropdown of the bar can carry it: only «(base)» (the NPC without the legendary) and
    ''' «[legendary]», with the state's one chosen. No list (no slot of the NPC draws one here): slot -1, list 0.</summary>
    Private Function SoloLegendaria(estado As MainForm.NPCVisualState, legendaria As UInteger) As DesplegableDeVariant
        Dim ops As New List(Of OpcionDeVariant) From {
            New OpcionDeVariant(TipoDeVariant.Base, 0UI, ("(base)", "")),
            New OpcionDeVariant(TipoDeVariant.Legendaria, legendaria, PartesDeLaLegendaria(legendaria), "[legendary]")}
        Return New DesplegableDeVariant(-1, 0UI, ops, If(estado.Legendaria <> 0UI, 1, 0), $"Legendary template: {EditorIdDe(legendaria)}")
    End Function

    ''' <summary>pre-S7 paso 6e: the anchor of choosing <paramref name="opcion"/> in the dropdown <paramref name="d"/> of the model
    ''' <paramref name="m"/> on the state <paramref name="estado"/> (<see cref="LeveledLeafPin.DeUnaVariante"/>). «[legendary]»: the
    ''' legendary anchored (P-LTPT; its slots draw the LTPT's lists). A leaf: with «Calc For Each Template» ONLY that slot (P6e-1); else every
    ''' slot that asks that list (one roll per list, 0x140309E4B..EA7). «(base)» (<see cref="SoloLegendaria"/>): the legendary left, every
    ''' other election kept. A leaf of the dropdown that carries «[legendary]» leaves the legendary; another dropdown's keeps it (rev6e-05:
    ''' with «Calc For Each Template», a slot only the LTPT's chain draws).</summary>
    Friend Function PinDeLaEleccion(estado As MainForm.NPCVisualState, npc As NPC_Data, m As ModeloDeVariant, d As DesplegableDeVariant,
                                    opcion As OpcionDeVariant) As LeveledLeafPin
        Dim cambios As New Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))
        If opcion.Tipo = TipoDeVariant.Legendaria Then Return LeveledLeafPin.DeUnaVariante(estado, cambios, opcion.Hoja)
        If opcion.Tipo = TipoDeVariant.Base Then Return LeveledLeafPin.DeUnaVariante(estado, cambios, 0UI)
        Dim legendaria = If(d.Opciones.Any(Function(o) o.Tipo = TipoDeVariant.Legendaria), 0UI, estado.Legendaria)
        If m.CalcEach Then
            cambios(d.Ranura) = (d.Lista, opcion.Hoja)
        Else
            Dim listas As IEnumerable(Of KeyValuePair(Of Integer, UInteger)) =
                If(legendaria = 0UI, ListasDeLasRanuras(npc).AsEnumerable(),
                   estado.HojasPorRanura.Select(Function(kv) New KeyValuePair(Of Integer, UInteger)(kv.Key, kv.Value.Lista)))
            For Each kv In listas
                If kv.Value = d.Lista Then cambios(kv.Key) = (d.Lista, opcion.Hoja)
            Next
        End If
        Return LeveledLeafPin.DeUnaVariante(estado, cambios, legendaria)
    End Function

    ' §3r (rev6-26, revisor\implementacion_paso6_r1.md): aca vivia la SEGUNDA ley de «que hoja de la lista L esta en pantalla»
    ' (TerminalDe / TerminalDeTraits / TerminalDeTraitsPublico / TerminalDeParaArnes, HojaQueReproduce / HojaQueReproducePublico /
    ' CadenaConHoja / ResultadoDeCadena, HojasDelHiloParaArnes y sus contadores de arnes): buscaba, sobre un estado que solo guardaba los
    ' terminales de Traits e Inventory, la hoja que los reproducia. Desde 6d el estado guarda la hoja de cada ranura y desde §3r el mapa de
    ' la resolucion (NPCVisualState.HojasPorLista), y la app lee de ahi por la misma sede que el render (HojaDeLaResolucion). Se borro
    ' entera: sin lector de produccion.

End Class

''' <summary>pre-S7 paso 6e: what an entry of «Variant» / «Outfit variant» is (propuesta §2.10.4).</summary>
Friend Enum TipoDeVariant
    ''' <summary>A leaf of HojasPosibles at the session's level.</summary>
    Hoja
    ''' <summary>A leaf that only comes out with another value of a global of the chain, « [after quest]».</summary>
    Marcada
    ''' <summary>The legendary template (P-LTPT), « [legendary]»; its <c>Hoja</c> is the LTPT.</summary>
    Legendaria
    ''' <summary>The list gives nothing: «(nothing: ...)» / «(no actor)»; its <c>Hoja</c> is the default object or 0.</summary>
    SinHoja
    ''' <summary>«(base)»: the NPC without the legendary, in the «Variant» that only carries «[legendary]» (P6e-2); its <c>Hoja</c> is 0.</summary>
    Base
End Enum

''' <summary>pre-S7 paso 6e: an entry of «Variant» / «Outfit variant» (immutable; its text is what the dropdown shows).</summary>
Friend NotInheritable Class OpcionDeVariant
    Public ReadOnly Tipo As TipoDeVariant
    Public ReadOnly Hoja As UInteger
    ''' <summary>The whole entry: «Name (EDID, FormID) [mark]» - the open list and the tooltip.</summary>
    Public ReadOnly Texto As String
    ''' <summary>The closed box (user decision of 12-dic): «Name [mark]».</summary>
    Public ReadOnly Corto As String
    ''' <param name="partes">The label's two parts (NpcDisplayHelpers.PartesDeLaEtiqueta for an NPC); <paramref name="marca"/> «[after
    ''' quest]», «[legendary]» or Nothing. The one place both texts are composed.</param>
    Public Sub New(tipo As TipoDeVariant, hoja As UInteger, partes As (Nombre As String, Detalle As String), Optional marca As String = Nothing)
        Me.Tipo = tipo : Me.Hoja = hoja
        Dim conMarca = Function(t As String) If(String.IsNullOrEmpty(marca), t, $"{t} {marca}")
        Me.Corto = conMarca(partes.Nombre)
        Me.Texto = conMarca(If(String.IsNullOrEmpty(partes.Detalle), partes.Nombre, $"{partes.Nombre} {partes.Detalle}"))
    End Sub
    ''' <summary>What Windows shows in the closed box while the dropdown is disabled (MainForm.MostrarEnLaBarra).</summary>
    Public Overrides Function ToString() As String
        Return Corto
    End Function
End Class

''' <summary>pre-S7 paso 6e: one dropdown of the bar (its slot, -1 for a list of section 2 and for the legendary-only «Variant»; its list; its entries; the one on screen, -1 if
''' none; its tooltip). Immutable.</summary>
Friend NotInheritable Class DesplegableDeVariant
    Public ReadOnly Ranura As Integer
    Public ReadOnly Lista As UInteger
    Public ReadOnly Opciones As IReadOnlyList(Of OpcionDeVariant)
    Public ReadOnly Elegida As Integer
    Public ReadOnly Tooltip As String
    Public Sub New(ranura As Integer, lista As UInteger, opciones As IReadOnlyList(Of OpcionDeVariant), elegida As Integer, tooltip As String)
        Me.Ranura = ranura : Me.Lista = lista : Me.Opciones = opciones : Me.Elegida = elegida : Me.Tooltip = tooltip
    End Sub
End Class

''' <summary>pre-S7 paso 6e: what the bar's «Slot» / «Variant» / «Outfit variant» show (NpcStateResolver.ModeloDeVariant /
''' ModeloDeVariantDeLista). Nothing in <c>Principal</c> («Variant») / <c>OutfitVariant</c> = that control is hidden (as with one entry, MainForm.MostrarEnLaBarra); <c>Ranuras</c> is only for «Calc
''' For Each Template».</summary>
Friend NotInheritable Class ModeloDeVariant
    Public RaizFormID As UInteger
    Public Lvln As Canon.ILvln
    Public CalcEach As Boolean
    Public Ranuras As List(Of Integer) = New List(Of Integer)()
    Public Principal As DesplegableDeVariant
    Public OutfitVariant As DesplegableDeVariant
End Class
