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

''' <summary>Build per-bucket NPC state (traits/inventory/model) + resolve body weights. Extracted from MainForm (pure stateless, no instance state, no UI). Real separate
''' class (NOT a partial). See 61-perf-mainform-split.</summary>
Friend NotInheritable Class NpcStateFactory
    Private Sub New()
    End Sub

    ''' <summary>Materialize NPC.MWGT into 3 concrete floats, applying the engine's "Default"
    ''' sentinel substitution rule. Each NPC.MWGT slot may come as Nothing (the parser flagged
    ''' it as Single.MaxValue, the wire encoding of "field not assigned" — see
    ''' RecordParsers.ReadOptionalFloat). Substitution rule:
    '''   • 0 Defaults → return as-is, do NOT renormalize (respect the record's data even if
    '''     it doesn't sum to 1).
    '''   • 1 Default  → fill the missing slot with clamp(1 - sum(other 2), 0, +∞). The two
    '''     explicit values stay untouched. Result sums to 1 unless the two explicit values
    '''     exceeded 1 (in which case the missing slot is 0 and the sum stays > 1).
    '''   • 2 Defaults → fill the missing slots from RACE.{Male|Female}DefaultWeight{X}, then
    '''     renormalize the 3 to sum=1 (skip if total is 0).
    '''   • 3 Defaults → use RACE.{Male|Female}DefaultWeight{X} verbatim; do NOT renormalize.
    ''' RACE defaults are read per-gender. If RACE doesn't carry the field (record &lt; v109),
    ''' fallback is 0.
    ''' Logs the raw → resolved transition when any substitution happened, for audit.</summary>
    Public Shared Function ResolveBodyWeights(traits As MainForm.TraitsState, race As Canon.IRace, isFemale As Boolean) As (Thin As Single, Muscular As Single, Fat As Single)
        Dim rawT = traits.WeightThin
        Dim rawM = traits.WeightMuscular
        Dim rawF = traits.WeightFat
        Dim defaultCount = 0
        If Not rawT.HasValue Then defaultCount += 1
        If Not rawM.HasValue Then defaultCount += 1
        If Not rawF.HasValue Then defaultCount += 1

        Dim resT As Single, resM As Single, resF As Single

        Select Case defaultCount
            Case 0
                resT = rawT.Value
                resM = rawM.Value
                resF = rawF.Value
            Case 1
                Dim a As Single, b As Single
                If Not rawT.HasValue Then
                    a = rawM.Value : b = rawF.Value
                    resT = Math.Max(0.0F, 1.0F - a - b) : resM = a : resF = b
                ElseIf Not rawM.HasValue Then
                    a = rawT.Value : b = rawF.Value
                    resT = a : resM = Math.Max(0.0F, 1.0F - a - b) : resF = b
                Else
                    a = rawT.Value : b = rawM.Value
                    resT = a : resM = b : resF = Math.Max(0.0F, 1.0F - a - b)
                End If
            Case 2
                Dim raceT = DefaultWeight(race, isFemale, DefaultWeightAxis.Thin)
                Dim raceM = DefaultWeight(race, isFemale, DefaultWeightAxis.Muscular)
                Dim raceF = DefaultWeight(race, isFemale, DefaultWeightAxis.Fat)
                resT = If(rawT, raceT)
                resM = If(rawM, raceM)
                resF = If(rawF, raceF)
                Dim sum = resT + resM + resF
                If sum > 0.0F Then
                    resT /= sum : resM /= sum : resF /= sum
                End If
            Case Else  ' 3
                resT = DefaultWeight(race, isFemale, DefaultWeightAxis.Thin)
                resM = DefaultWeight(race, isFemale, DefaultWeightAxis.Muscular)
                resF = DefaultWeight(race, isFemale, DefaultWeightAxis.Fat)
        End Select

        If defaultCount > 0 Then
            Dim rawStr = $"({(If(rawT.HasValue, rawT.Value.ToString("F3"), "Default"))},{(If(rawM.HasValue, rawM.Value.ToString("F3"), "Default"))},{(If(rawF.HasValue, rawF.Value.ToString("F3"), "Default"))})"
        End If

        Return (resT, resM, resF)
    End Function

    Private Enum DefaultWeightAxis
        Thin
        Muscular
        Fat
    End Enum

    ''' <summary>RACE.{Male|Female}DefaultWeight{Thin|Muscular|Fat}: exclusivo de Fallout 4 (el DATA de
    ''' Skyrim no declara esos floats — el parser viejo tampoco los llenaba nunca para Skyrim, así que
    ''' 0 acá reproduce el mismo comportamiento).
    ''' <para>Que el campo ESTÉ no significa que traiga un valor: puede traer el centinela que le dice
    ''' al motor que use el suyo. Se filtra con el mismo predicado que los pesos del NPC — antes acá
    ''' sólo se miraba la presencia, y una raza con el centinela devolvía una magnitud absurda que
    ''' terminaba escalando los huesos.</para></summary>
    Private Shared Function DefaultWeight(race As Canon.IRace, isFemale As Boolean, axis As DefaultWeightAxis) As Single
        Dim raceFo4 = TryCast(race, Canon.RaceFO4)
        If raceFo4 Is Nothing Then Return 0.0F
        Select Case axis
            Case DefaultWeightAxis.Thin
                If isFemale Then
                    Return PesoOCero(raceFo4.FemaleDefaultWeightThinPresente, raceFo4.FemaleDefaultWeightThin)
                End If
                Return PesoOCero(raceFo4.MaleDefaultWeightThinPresente, raceFo4.MaleDefaultWeightThin)
            Case DefaultWeightAxis.Muscular
                If isFemale Then
                    Return PesoOCero(raceFo4.FemaleDefaultWeightMuscularPresente, raceFo4.FemaleDefaultWeightMuscular)
                End If
                Return PesoOCero(raceFo4.MaleDefaultWeightMuscularPresente, raceFo4.MaleDefaultWeightMuscular)
            Case Else ' Fat
                If isFemale Then
                    Return PesoOCero(raceFo4.FemaleDefaultWeightFatPresente, raceFo4.FemaleDefaultWeightFat)
                End If
                Return PesoOCero(raceFo4.MaleDefaultWeightFatPresente, raceFo4.MaleDefaultWeightFat)
        End Select
    End Function

    ''' <summary>El peso por defecto de la raza, o cero cuando el campo no está o trae el centinela
    ''' de "sin valor".</summary>
    Private Shared Function PesoOCero(presente As Boolean, valor As Single) As Single
        If Not presente Then Return 0.0F
        If Canon.CanonInterpretacion.EsPesoSinValor(valor) Then Return 0.0F
        Return valor
    End Function

    ''' <summary>pre-S7 paso 5 (5.4, rev-04, rev-20): THE one caller of <see cref="RaceBehaviorResolver.Resolver"/> from an NPC's traits - the
    ''' race, bit 0 and bit 19 of the same traits NPC_ (<see cref="CreateOwnTraitsState"/> seeds them; <see cref="ProyectarEstado"/> copies
    ''' them into the state). The animation bar (the project, the list) and PrepareSkeleton (the rig) read the behavior it gives; the 3D
    ''' skeleton (the ANAM) and the face skeleton keep the raw sex.</summary>
    ''' <summary>Servoarmadura (re.md §4): THE race a thing of the view reads when it is the race the game «sees» - Actor vt+0x488 (0x140CA72B0) gives the
    ''' ExtraPowerArmor's race, else the base's: the 3D skeleton (0x140510340), the project, rig and clips (0x140E14680 / 0x140E14690), the sex of the
    ''' animations (0x140C5D950), the race height (0x1404FF88D -> 0x14065A450) and the BPTD (0x140249F12). The skin, the ARMA that counts, the head
    ''' slots, the hair and the face read the base race (RaceFormID).</summary>
    Friend Shared Function RazaDeLaVista(st As MainForm.NPCVisualState) As UInteger
        If st Is Nothing Then Return 0UI
#If DEBUG Then
        ' mutant pa-raza-de-base (CierreEnLoteNpcGate --pa entrada, [pa-race]): everything with the base race
        If NpcGateMutant.Activo("pa-raza-de-base") Then Return st.RaceFormID
#End If
        Return If(st.RazaQueSeVe <> 0UI, st.RazaQueSeVe, st.RaceFormID)
    End Function

    Friend Shared Function ParaLosRasgos(st As MainForm.NPCVisualState, pm As PluginManager) As ResolvedRaceBehavior
        If st Is Nothing OrElse pm Is Nothing Then Return Nothing
#If DEBUG Then
        ' EstadoAbGate --poses-raza's directed mutant: the behavior from the state's ROOT NPC_ record (its own race and bits), not from the
        ' traits NPC the state's sort chose (dies in [prl-del-sorteado]: a chain that ends in a leveled list).
        If NpcGateMutant.Activo("prl-rasgos-de-la-raiz") Then
            Dim rec = pm.GetRecord(st.RootNpcFormID)
            Dim raiz = If(rec Is Nothing OrElse rec.Header.Signature <> "NPC_", Nothing, Canon.CanonRecords.Npc(rec, pm))
            If raiz IsNot Nothing Then Return RaceBehaviorResolver.Resolver(raiz.Race, raiz.ConfigurationFlagsFemale, RaceBehaviorResolver.AnimacionesDelOtroSexo(raiz), st.PalabrasClave, pm)
        End If
#End If
        ' servoarmadura: the project, rig, clips and sex of the animations are the race the view uses (RazaDeLaVista, re.md §4)
        Return RaceBehaviorResolver.Resolver(RazaDeLaVista(st), st.IsFemale, st.AnimacionesDelOtroSexo, st.PalabrasClave, pm)
    End Function

    ''' <param name="pm">⛔ OBLIGATORIO en los DOS juegos (gd-12 §14.3, gd12-23). En Skyrim SE el QNAM del estado es el que CARGA
    ''' el juego, y para un record sin QNAM eso necesita recorrer las versiones anteriores del FormID en el orden de carga
    ''' (<c>SseFaceTintComposer.QnamCargadoPorElJuego</c>). En Fallout 4 no se usa, pero un llamador que pasara Nothing sería un
    ''' error de cableado que reventaría el día que ese camino corra en SSE: por eso la guarda tira en los dos.</param>
    Public Shared Function CreateOwnTraitsState(npc As NPC_Data, pm As PluginManager,
                                                <System.Runtime.CompilerServices.CallerMemberName> Optional llamador As String = "") As MainForm.TraitsState
        If pm Is Nothing Then Throw New ArgumentNullException(NameOf(pm), $"CreateOwnTraitsState: the PluginManager is required in both games (caller: {llamador}).")
        ' [TEST: TPLT-traits-bucket] HeadTexture/HairColor/FacialHairColor/HeadParts/QNAM
        ' now seeded here so they ride the Traits chain walk.
        Dim state As New MainForm.TraitsState With {
            .SourceFormID = npc.FormID,
            .IsFemale = npc.Record.ConfigurationFlagsFemale,
            .AnimacionesDelOtroSexo = RaceBehaviorResolver.AnimacionesDelOtroSexo(npc.Record),
            .RaceFormID = npc.Record.Race,
            .SkinFormID = npc.Record.Skin,
            .WeightThin = npc.Record.PesoQueLeeElMotor(0),
            .WeightMuscular = npc.Record.PesoQueLeeElMotor(1),
            .WeightFat = npc.Record.PesoQueLeeElMotor(2),
            .HeadTextureFormID = npc.Record.HeadTexture,
            .HairColorFormID = npc.Record.HairColor,
            .FacialHairColorFormID = npc.Record.ColorDeBarba()
        }
        ' EL QNAM DEL ESTADO (gd-12 §10.2.3). Skyrim SE: el que CARGA el juego, con el lector unico
        ' (SseFaceTintComposer.QnamCargadoPorElJuego: byte bajo de cvttss2si, el recorrido de versiones, (0,0,0) sin ninguna), y
        ' siempre hay tono: el juego siempre tiene bytes. Fallout 4 conserva su lector y su alfa (no hay RE de su carga en gd-12).
        If npc.Game = Config_App.Game_Enum.Skyrim Then
            state.HasTextureLighting = True
            state.TextureLightingColor = SseFaceTintComposer.QnamCargadoPorElJuego(pm, npc)
        Else
            state.HasTextureLighting = npc.Record.TextureLightingRedPresente
            state.TextureLightingColor = npc.Record.ColorDeIluminacionDeTextura()
        End If
        state.HeadPartFormIDs.AddRange(npc.Record.PartesDeCabeza())
        ' [TEST: TPLT-traits-bucket] OBTE/OBTS rides the Traits walk (measured: inherited via Use Traits,
        ' never Use Model/Animation — see TraitsState). Own OBTS for a non-inheriting NPC; the chain walk
        ' replaces it with the template source's when Use Traits is set (e.g. Mr Gutsy rank variants).
        state.ObjectTemplateCombinations.AddRange(npc.Record.CombinacionesDelNpc())
        state.HasObjectTemplate = npc.Record.TieneCombinaciones()
        state.AttachParentSlotFormIDs.AddRange(npc.Record.RanurasDeEnganche())
        Return state
    End Function

    Public Shared Function CreateOwnInventoryState(npc As NPC_Data) As MainForm.InventoryState
        Return New MainForm.InventoryState With {
            .SourceFormID = npc.FormID,
            .DefaultOutfitFormID = npc.Record.DefaultOutfit,
            .SleepOutfitFormID = npc.Record.SleepingOutfit
        }
    End Function


    ''' <summary>The FormID to read FACE/BODY appearance (tint, chargen + face-bone morphs, MRSV,
    ''' skin-tone, FaceGen NIF) from: the resolved Traits source (inherited) when set, else the NPC's
    ''' own FormID. For a non-inheriting NPC this equals the root, so every read is byte-identical to
    ''' before — only template-inheriting NPCs change. Mirrors how HeadPartFormIDs/Hair already resolve
    ''' from the Traits source. Replaces the old ModelSourceFormID-or-root pattern, which always fell to
    ''' root because ModelSourceFormID was never wired in the render path.</summary>
    ''' <summary>⛔⛔ LA SEDE UNICA de "de un record sale un estado visual". Antes esta ley estaba
    ''' escrita DOS veces — una en el render y otra en el bake— y las dos **ya divergian por ORDEN**.
    ''' <para>⛔ <paramref name="npcData"/> es de donde salen los DATOS (en el render, la SOMBRA: el
    ''' terminal con el overlay de autoria aplicado). <paramref name="root"/> es de donde sale la
    ''' IDENTIDAD (el NPC que el usuario esta mirando). No son el mismo, y confundirlos es lo que
    ''' rompia `_appliedPresets(Root)`.</para>
    ''' <para>⛔ `traits` **no es parametro**: se computa aca y se DEVUELVE, asi que ningun llamador
    ''' puede pasar otro. El bake y el render quedan obligados a la misma ley — que es todo el punto
    ''' de que exista esta funcion.</para>
    ''' <para>Escribe 21 de los 30 campos de `NPCVisualState`. Los otros NUEVE quedan sin escribir A
    ''' PROPOSITO y estan nombrados abajo: `ModelSourceFormID` (el render lo deja en 0),
    ''' `ExplicitHeadTextureFormID` y los tres pesos (los pone `ApplyRaceFallbacks`, que corre
    ''' despues), `VariantLabel` (lo pone el
    ''' llamador de variantes) y los dos de `Loadout*` (los escribe solo `MainForm`, sobre un clon).
    ''' El A/B compara los 30 por REFLEXION: si manana aparece un campo 31 y esta funcion no lo
    ''' escribe, el gate lo ve.</para></summary>
    ''' <param name="traitsSourceFid">⛔⛔ EL TERMINAL DE LA CADENA, dicho por el que ya lo camino.
    ''' <para>Antes esto se DEDUCIA de `npcData`, y funcionaba por accidente: la sombra ERA el record de la
    ''' plantilla, asi que preguntarle "de quien sos" daba la plantilla. Desde que la sombra se arma sobre
    ''' la BASE —el record propio del NPC con los campos del bit 0— preguntarle da el NPC mismo, y el estado
    ''' perdia de que plantilla hereda.</para>
    ''' <para>⛔ Importa mas de lo que parece: `FaceAppearanceSourceFormID` sale de aca y decide DE QUIEN
    ''' se cargan los archivos de FaceGen. Con el bit 0 arriba el juego carga los de la PLANTILLA, asi que
    ''' un heredero que dijera "yo" cargaria los suyos, que no existen.</para></param>
    ''' <summary>⛔⛔ EL ESTADO CON EL QUE SE HORNEA, de punta a punta y en UNA sede: resolver el
    ''' overlay --caminando la cadena-- proyectar sobre la base del horneado con SU terminal, sellar
    ''' `ModelSourceFormID` y correr los fallbacks de raza.
    ''' <para>⛔ Existe porque el unico caso que compara la sede del render con la del bake tenia el lado
    ''' del bake escrito a mano: `ProyectarEstado(npc, npc, ..., npc)`, sin caminar la cadena, con el record
    ''' propio como base y sin terminal. Es decir que la comparacion no median dos sedes sino una sede y una
    ''' tercera cosa -- y encima en el campo que esta ola vino a unificar.</para>
    ''' <para>⛔ `presetDeDibujo:=Nothing` es deliberado y NO se toca desde aca: el estado del horneado no
    ''' lleva `SkinToneOffset`, y el unico consumidor del offset tiene todos sus llamadores en el render.
    ''' Pasarle el preset «porque parece mas completo» cambiaria BYTES HORNEADOS.</para>
    ''' <para>Devuelve los tres, no solo el estado: el horneado necesita tambien el record resuelto (raza,
    ''' genero, capas de tinte) y el `traits` de ESTA proyeccion, no uno recalculado.</para></summary>
    ''' <param name="lectura">⛔⛔ RONDA 20b (D2): la lectura de la cadena (records y hoja). OBLIGATORIA; ver
    ''' <see cref="NpcRecordOverlay.ResolveOverlaidNpcData"/>.</param>
    Public Shared Function EstadoDelHorneado(npcFormID As UInteger,
                                             pluginManager As PluginManager,
                                             lectura As LecturaDeCadena,
                                             appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset),
                                             Optional lmSkinTemplateResolver As NpcRecordOverlay.ResolveLmSkinTemplateDelegate = Nothing,
                                             Optional resHeadParts As ResolucionDeHeadParts = Nothing) _
                                             As (Datos As NPC_Data,
                                                 Estado As MainForm.NPCVisualState,
                                                 Traits As MainForm.TraitsState)
        Dim baseDelHorneado As NPC_Data = Nothing
        Dim terminalDelHorneado As UInteger = 0UI
        Dim npcData = NpcRecordOverlay.ResolveOverlaidNpcData(npcFormID, pluginManager, lectura, appliedPresets,
                                                              lmSkinTemplateResolver,
                                                              baseDelHorneado, terminalDelHorneado,
                                                              resHeadParts)
        If npcData Is Nothing Then Return (Nothing, Nothing, Nothing)
        ' ⛔ SIN FECHA A PROPOSITO, y es seguro por construccion: el estado del horneado NO se publica en
        ' `LastRenderedState`, asi que nadie lo usa como cache de la base; y si algun dia se publicara, `Nothing`
        ' se lee como VENCIDA y el consumidor recalcula. Poner una fecha inventada aca -- `npcData`, que es el
        ' record YA compuesto con el overlay y no el parse del que salio la base -- seria peor: diria "fresca"
        ' sobre una instancia que no es la que la sesion tiene.
        Dim proy = ProyectarEstado(npcData, pluginManager, npcData,
                                   CreateOwnInventoryState(npcData),
                                   presetDeDibujo:=Nothing,
                                   recordBase:=If(baseDelHorneado, npcData),
                                   baseArmadaDesde:=Nothing,
                                   baseArmadaDesdeTerminal:=Nothing,
                                   traitsSourceFid:=terminalDelHorneado)
        ' `ModelSourceFormID` es dato del BAKE, no de la proyeccion: el render lo deja en 0.
        proy.Estado.ModelSourceFormID = npcFormID
        ' Fallbacks de raza del motor (WNAM=0 -> RACE.SkinFormID, partes/textura/pelo -> defaults de la
        ' raza, centinela de MWGT). ⛔ Con el `traits` de LA PROYECCION, no con uno recalculado.
        Dim esPrenda = lectura.EsPrenda
#If DEBUG Then
        ' EstadoAbGate --notices [ntc-race-skin]'s directed mutant: the bake does not know the garments being edited
        If NpcGateMutant.Activo("bake-skin-by-load-order") Then esPrenda = Nothing
#End If
        NpcStateResolver.ApplyRaceFallbacks(proy.Estado, proy.Traits, pluginManager, esPrenda:=esPrenda)
        EleccionesDelHorneado(proy.Estado, npcFormID, lectura, pluginManager)
#If DEBUG Then
        ' mutant horneado-atuendo-del-terminal (§3s, rev6-32, EstadoAbGate --g16 G16-c): the bake takes the outfit from the record of the
        ' Inventory terminal of its own chain (the same walk as the render's FuenteDelRender: the bucket's bit, then the chain seat with this
        ' reading's leaf policy) instead of the own record; G16-c has to go red exactly in the outfit populations
        If NpcGateMutant.Activo("horneado-atuendo-del-terminal") Then
            Dim pol = lectura.Resuelta(npcFormID)
            Dim raiz = pol.Leer(npcFormID)
            If raiz IsNot Nothing AndAlso raiz.Record IsNot Nothing AndAlso
               NpcTemplateHelpers.HasTemplateFlag(raiz.Record.ConfigurationTemplateFlags, NPC_TemplateCategory.Inventory) Then
                Dim r = NpcTemplateMaterializer.ResolverCadena(raiz, NPC_TemplateCategory.Inventory, pol.Leer, pol.Hoja,
                                                               NpcTemplateHelpers.FirmaDeRecord(pluginManager), plantillaDeLaRaiz:=pol.Legendaria)
                If r.Source IsNot Nothing Then
                    Dim inv = CreateOwnInventoryState(r.Source)
                    proy.Estado.DefaultOutfitFormID = inv.DefaultOutfitFormID
                    proy.Estado.SleepOutfitFormID = inv.SleepOutfitFormID
                End If
            End If
        End If
#End If
        Return (npcData, proy.Estado, proy.Traits)
    End Function

    ''' <summary>⛔⛔ pre-S7 paso 6d (rv-82, RENDER == BAKE, decision del usuario del 5-dic; propuesta §2.10.4 «El horneado, el guardado y los
    ''' tintes con la misma eleccion que la vista»): el estado del horneado lleva las MISMAS elecciones que la vista, de la misma politica
    ''' (<see cref="LecturaDeCadena.Resuelta"/>):
    ''' <list type="bullet">
    ''' <item>con pantalla (<c>MainForm.LecturaDeHorneado</c>, el NPC en pantalla): las del estado publicado, copiadas (la hoja de cada
    ''' ranura, el List level, la legendaria, la combinacion con su contexto, la ropa con su contexto);</item>
    ''' <item>sin pantalla (Bake All, la CLI, un NPC que no esta en pantalla): la ley con los valores por omision: List level 1, sin
    ''' legendaria; la hoja de cada ranura que pide una lista, la de la politica sin pantalla (<c>NpcTemplateHelpers.HojaSinPantalla</c>);
    ''' el contexto del selector, el de la cadena de la ranura 0 (el primer camino en profundidad hasta su hoja, como el ancla del render,
    ''' sin palabra epica: sin pantalla no hay tirada; 0x140309F6C..F7E), y la combinacion y «Don't Use All», la primera candidata en el
    ''' orden del motor (<c>ObjectTemplateSelectorLaw.ElegirSinPantallaNpc</c>). Sin ropa: el horneado no viste (0 usos de la
    ''' ropa en FaceGenBuilder / FaceGenBuildPipeline).</item></list>
    ''' El horneado no LEE la combinacion (0 usos en FaceGenBuilder, FaceGenBuildPipeline, BakeAllRunner, FaceTintLayerBuilder y
    ''' NpcRecordOverlay; solo el render la usa): las elecciones viajan en el estado para que la vista anclada al horneado (EstadoAbGate G16,
    ''' [render-igual-bake]) sea la misma, no para cambiar bytes horneados.
    ''' <para>§3q (rev6-18 del revisor, orden del 13-oct «chequeos de gate no en Release»): el consumidor de PRODUCCION de cada campo,
    ''' censado (FaceGenBuilder, FaceGenBuildPipeline, BakeAllRunner, FaceTintLayerBuilder, NpcRecordOverlay, NpcOverrideSaver, la CLI):
    ''' la hoja de cada ranura y el List level los lee el aviso del horneado SSE «sin actor» (<c>FaceGenBuilder.BuildCharGen</c>, :843-845),
    ''' asi que se calculan en Debug y en Release; la combinacion y su contexto, la ropa y su contexto y la legendaria del estado no los lee
    ''' ningun consumidor de produccion (solo EstadoAbGate G16 y [render-igual-bake]): se calculan solo en Debug.</para></summary>
    Private Shared Sub EleccionesDelHorneado(st As MainForm.NPCVisualState, raizFormID As UInteger, lectura As LecturaDeCadena,
                                             pm As PluginManager)
        Dim politica = lectura.Resuelta(raizFormID)
        Dim e = politica.Elecciones
        st.HojasPorRanura.Clear()
        st.EleccionesDeRopa.Clear()
        st.ContextoLlkcDeRopa.Clear()
        If e IsNot Nothing Then
            st.NivelDeLista = Math.Max(1, e.NivelDeLista)
            For Each kv In e.HojasPorRanura
                st.HojasPorRanura(kv.Key) = kv.Value
            Next
#If DEBUG Then
            st.Legendaria = e.Legendaria
            st.ObjectTemplateEleccion = e.OtEleccion
            st.ObjectTemplateContexto = If(e.Contexto, ObjectTemplateSelectorLaw.Contexto.Vacio)
            For Each kv In e.EleccionesDeRopa
                st.EleccionesDeRopa(kv.Key) = kv.Value
            Next
            For Each kv In e.ContextoLlkcDeRopa
                st.ContextoLlkcDeRopa(kv.Key) = kv.Value
            Next
#End If
            Return
        End If
        st.NivelDeLista = 1
        st.Legendaria = 0UI
        Dim raiz = politica.Leer(raizFormID)
        If raiz Is Nothing OrElse raiz.Record Is Nothing Then Return
        For Each kv In NpcTemplateHelpers.HojasPorRanuraDe(raiz, politica.Hoja, politica.Leer, pm)
            st.HojasPorRanura(kv.Key) = kv.Value
        Next
#If DEBUG Then
        If st.ObjectTemplateCombinations.Count = 0 Then
            st.ObjectTemplateEleccion = Nothing
            st.ObjectTemplateContexto = ObjectTemplateSelectorLaw.Contexto.Vacio
            Return
        End If
        Dim ctx = ObjectTemplateSelectorLaw.Contexto.Vacio
        Dim r0 As (Lista As UInteger, Hoja As UInteger)
        If st.HojasPorRanura.TryGetValue(0, r0) AndAlso r0.Hoja <> 0UI AndAlso
           r0.Hoja <> LeveledListLaw.HojaPorDefecto(pm, LeveledListLaw.JuegoDeLaSesion()) Then
            Dim camino = NpcTemplateHelpers.CaminoHasta(r0.Lista, r0.Hoja, pm, Nothing, New HashSet(Of UInteger)())
            If camino.Count > 0 Then
                ctx = ObjectTemplateSelectorLaw.Contexto.DeLaCadena(
                    camino.Select(Function(l) DirectCast(ObjectTemplateSelectorLaw.LlkcDe(pm.GetRecord(l), pm), IEnumerable(Of (Palabra As UInteger, Chance As UInteger)))),
                    1UI, Array.Empty(Of UInteger)())
            End If
        End If
        st.ObjectTemplateContexto = ctx
        st.ObjectTemplateEleccion = ObjectTemplateSelectorLaw.ElegirSinPantallaNpc(st.ObjectTemplateCombinations, st.AttachParentSlotFormIDs,
                                                                                   st.RaceFormID, ctx, pm)
#End If
    End Sub

    ''' <param name="baseArmadaDesde">⛔⛔ LA FECHA DE LA BASE, y viaja por el MISMO camino OBLIGATORIO que la
    ''' base por el mismo motivo: son una cosa. Es la instancia de parse del record PROPIO de la que se derivo
    ''' <paramref name="recordBase"/>; <paramref name="baseArmadaDesdeTerminal"/> es la del TERMINAL de Traits
    ''' cuando el NPC hereda. `Nothing` = SIN FECHA, y el consumidor
    ''' (<c>MainForm.RecordEfectivoParaAutoria</c>) trata la base sin fecha como VENCIDA. Ver
    ''' <c>MainForm.NPCVisualState.BaseArmadaDesde</c>.
    ''' <para>⛔ Se sella ACA y no en el resolver: la base entra al estado en esta funcion, y con la fecha puesta
    ''' afuera quedaban DOS dueños de la misma cosa -- el horneado, que proyecta por esta misma fabrica, nacia con
    ''' base y sin fecha. Es el agujero que el comentario de la base dice haber cerrado a proposito.</para></param>
    ''' <param name="pm">⛔ OBLIGATORIO en los dos juegos: ver <see cref="CreateOwnTraitsState"/>.</param>
    Public Shared Function ProyectarEstado(npcData As NPC_Data, pm As PluginManager, root As NPC_Data,
                                           inventory As MainForm.InventoryState,
                                           presetDeDibujo As LooksmenuLoader.LooksmenuPreset,
                                           recordBase As NPC_Data,
                                           baseArmadaDesde As NPC_Data,
                                           baseArmadaDesdeTerminal As NPC_Data,
                                           Optional traitsSourceFid As UInteger = 0UI,
                                           <System.Runtime.CompilerServices.CallerMemberName> Optional llamador As String = "") _
                                           As (Estado As MainForm.NPCVisualState, Traits As MainForm.TraitsState)
        If pm Is Nothing Then Throw New ArgumentNullException(NameOf(pm), $"ProyectarEstado: the PluginManager is required in both games (caller: {llamador}).")
        Dim traits = CreateOwnTraitsState(npcData, pm)
        If traitsSourceFid <> 0UI Then traits.SourceFormID = traitsSourceFid

        ' ⛔⛔ LA BASE VIAJA DESDE ACA, no desde el resolver. Mientras la asignaba el
        ' resolver, el HORNEADO -que proyecta por esta misma fabrica- nacia sin ella, y los tres
        ' compositores del bake devuelven Nothing con un estado sin base: el color de piel del
        ' material horneado dejaba de salir de la capa de tono y salia del QNAM crudo. Es
        ' obligatorio y no opcional A PROPOSITO: un `Optional ... = Nothing` habria dejado el mismo
        ' agujero abierto en silencio para el proximo que proyecte un estado.
        Dim st As New MainForm.NPCVisualState With {
            .FormID = root.FormID,
            .RecordBase = recordBase,
            .BaseArmadaDesde = baseArmadaDesde,
            .BaseArmadaDesdeTerminal = baseArmadaDesdeTerminal,
            .RootNpcFormID = root.FormID,
            .IsFemale = traits.IsFemale,
            .AnimacionesDelOtroSexo = traits.AnimacionesDelOtroSexo,
            .PalabrasClave = npcData.Record.PalabrasClave(),
            .RaceFormID = traits.RaceFormID,
            .SkinFormID = traits.SkinFormID,
            .HeadTextureFormID = traits.HeadTextureFormID,
            .HairColorFormID = traits.HairColorFormID,
            .FacialHairColorFormID = traits.FacialHairColorFormID,
            .HasTextureLighting = traits.HasTextureLighting,
            .TextureLightingColor = traits.TextureLightingColor,
            .SseHairColorRgb = npcData.SseHairColorRgb,
            .TraitsSourceFormID = traits.SourceFormID,
            .InventorySourceFormID = inventory.SourceFormID,
            .DefaultOutfitFormID = inventory.DefaultOutfitFormID,
            .SleepOutfitFormID = inventory.SleepOutfitFormID,
            .HeadDiffuseAlphaTest = (root.Game = Config_App.Game_Enum.Fallout4) AndAlso
                                    (root.Record.ConfigurationFlags And &H1000000UI) <> 0UI,
            .SkinToneOffset = SkinToneQnamOffset.CloneOrNothing(
                                  If(presetDeDibujo Is Nothing, Nothing, presetDeDibujo.SkinToneOffset))
        }
        st.HeadPartFormIDs.AddRange(traits.HeadPartFormIDs)
        st.ObjectTemplateCombinations.AddRange(traits.ObjectTemplateCombinations)
        st.HasObjectTemplate = traits.HasObjectTemplate
        st.AttachParentSlotFormIDs.AddRange(traits.AttachParentSlotFormIDs)
        Return (st, traits)
    End Function

    ''' <summary>⛔⛔ DE QUE NPC SALEN LOS ARCHIVOS DE CARA. Medido en los dos motores, no supuesto:
    ''' el juego camina la cadena de plantillas hasta el ULTIMO eslabon y usa EL FORMID DE ESE para armar la
    ''' ruta del FaceGen.
    ''' <para>Fallout 4: recorre `TESNPC+0x270` en 0x140658E80..0x140658EAA, lee el FormID en 0x140658ECE
    ''' (`mov ebx, [rbx+0x14]`) y formatea en 0x140658EE4.
    ''' Skyrim SE: recorre `TESNPC+0x1F0` en 0x1403C2E20..0x1403C2E49, lee el FormID en 0x1403C2E6D y
    ''' formatea en 0x1403C2E83.</para>
    ''' <para>⛔ Ese campo de la cadena es de los que el bit 0 ESCRIBE (+0x270 en Fallout, +0x1F0 en
    ''' Skyrim; los dos estan en el censo de lo que la copia escribe en el destino), o sea que la copia de
    ''' plantilla es la que lo deja apuntando. Por eso un heredero se dibuja con la cara de su plantilla
    ''' aunque el resto sea suyo: no es una regla de la app, es el nombre del archivo que el motor abre.</para>
    ''' <para>⛔ Es el ULTIMO eslabon, no el primero: si X hereda de T1 y T1 de T2, la cara sale de T2.</para></summary>
    Public Shared Function FaceAppearanceSourceFormID(state As MainForm.NPCVisualState) As UInteger
        If state Is Nothing Then Return 0UI
        Return If(state.TraitsSourceFormID <> 0UI, state.TraitsSourceFormID, state.FormID)
    End Function
End Class
