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
    Private Shared ReadOnly _rngLock As New Object()
    Private Shared _rng As New Random()

    ''' <summary>Fija la semilla del sorteo de LVLN para que una corrida sea REPRODUCIBLE. Existe por la
    ''' misma razón que <see cref="OutfitResolver.SetSeed"/>: un A/B del render compara dos árboles del
    ''' código sobre el MISMO sujeto, y si el sorteo de la plantilla devuelve un NPC distinto en cada
    ''' mitad, toda la comparación es ruido. ⛔ No cambia el comportamiento de la app: sin llamarla, el
    ''' <c>Random</c> sigue naciendo sin semilla, exactamente como antes.</summary>
    Public Shared Sub SetSeed(seed As Integer)
        SyncLock _rngLock
            _rng = New Random(seed)
        End SyncLock
    End Sub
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
    ''' <para>⛔⛔ DOS HOJAS, UNA POR CADENA. Traits e Inventory se resuelven POR BUCKET y pueden pasar por
    ''' listas niveladas distintas, asi que anclar una sola dejaba la otra sorteando: medido, 181 NPC de FO4 y
    ''' 281 de SSE cambiaban de ATUENDO entre dos resoluciones del mismo NPC. Sin sobrecarga de un argumento
    ''' a proposito: un llamador que se olvide de la hoja de Inventory tiene que decirlo con un 0 explicito,
    ''' no heredarlo en silencio.</para></summary>
    Friend NotInheritable Class LeveledLeafPin
        Public ReadOnly TraitsLeaf As UInteger
        Public ReadOnly InventoryLeaf As UInteger
        Public Sub New(traitsLeaf As UInteger, inventoryLeaf As UInteger)
            Me.TraitsLeaf = traitsLeaf
            Me.InventoryLeaf = inventoryLeaf
        End Sub
        ''' <summary>El gesto de azar: las dos cadenas vuelven a sortear.</summary>
        Public Shared ReadOnly Reroll As New LeveledLeafPin(0UI, 0UI)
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
                                        Optional pin As LeveledLeafPin = Nothing) As MainForm.NPCVisualState
        ' Fresh LVLN pick cache for this resolution — ensures consistent picks across categories
        _lvlnPickCache = New Dictionary(Of UInteger, UInteger)()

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
        Dim pinnedTraitsLeaf As UInteger = 0UI
        Dim pinnedInventoryLeaf As UInteger = 0UI
        If pin IsNot Nothing Then
            pinnedTraitsLeaf = pin.TraitsLeaf
            pinnedInventoryLeaf = pin.InventoryLeaf
        Else
            ' If/Else explicito, NO ternario: ver el doc de LeveledLeafPin.
            Dim mostrado As MainForm.NPCVisualState = Nothing
            If host IsNot Nothing Then mostrado = host.LastRenderedState
            If mostrado IsNot Nothing AndAlso mostrado.RootNpcFormID = npc.FormID Then
                pinnedTraitsLeaf = mostrado.TraitsSourceFormID
                pinnedInventoryLeaf = mostrado.InventorySourceFormID
            End If
        End If

        Dim warnings As New List(Of String)
        Dim traits = ResolveTraitsStateFromNPC(npc.FormID, warnings, pinnedTraitsLeaf, pinnedInventoryLeaf)
        Dim inventory = ResolveInventoryStateFromNPC(npc.FormID, warnings, pinnedInventoryLeaf, pinnedTraitsLeaf)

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
        ' state.IsFemale: skeleton (ResolveSkeletonKey), height + body-weight bone-scaling (GetRaceHeight /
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
        ApplyRaceFallbacks(state, traits, _ctx.PluginManager, AddressOf _ctx.ParseRaceCanonCached)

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
                state.SkinFormID = overlayPreset.SkinFormIDOverride.Value
                If state.SkinFormID = 0UI Then
                    Dim raceRec2 = _ctx.PluginManager.GetRecord(state.RaceFormID)
                    If raceRec2 IsNot Nothing AndAlso raceRec2.Header.Signature = "RACE" Then
                        state.SkinFormID = Canon.CanonInterpretacion.SkinDe(_ctx.ParseRaceCanonCached(raceRec2))
                    End If
                End If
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
                    If tpl.SkinArmoFormID <> 0UI Then state.SkinFormID = tpl.SkinArmoFormID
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

        Return state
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
        For Each kv In state.LoadoutArmorContextKeywords
            clone.LoadoutArmorContextKeywords(kv.Key) = New List(Of UInteger)(kv.Value)
        Next
        clone.ObjectTemplateOMODFormIDs.AddRange(state.ObjectTemplateOMODFormIDs)
        clone.ObjectTemplateCombinations.AddRange(state.ObjectTemplateCombinations)
        clone.HasObjectTemplate = state.HasObjectTemplate
        clone.AttachParentSlotFormIDs.AddRange(state.AttachParentSlotFormIDs)
        Return clone
    End Function

    ''' <param name="parseRace">Optional cached RACE parser (NpcRenderContext.ParseRaceCanonCached). Falls back to a
    ''' direct <c>Canon.CanonRecords.Race</c> when Nothing — keeps the offline bake path pure.</param>
    Friend Shared Sub ApplyRaceFallbacks(state As MainForm.NPCVisualState, traits As MainForm.TraitsState, pluginManager As PluginManager,
                                         Optional parseRace As Func(Of PluginRecord, Canon.IRace) = Nothing)
        AplicarFallbacksDeRazaCore(state, traits, pluginManager, parseRace)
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

    Private Shared Sub AplicarFallbacksDeRazaCore(state As MainForm.NPCVisualState, traits As MainForm.TraitsState,
                                                  pluginManager As PluginManager,
                                                  parseRace As Func(Of PluginRecord, Canon.IRace))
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
        If state.SkinFormID = 0UI Then
            state.SkinFormID = Canon.CanonInterpretacion.SkinDe(race)
        End If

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

    Friend Function ResolveSkeletonKey(state As MainForm.NPCVisualState, warnings As List(Of String)) As String
        If state Is Nothing OrElse state.RaceFormID = 0UI Then Return ""

        Dim raceRec = _ctx.PluginManager.GetRecord(state.RaceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return ""

        ' The library's one choice by sex (RaceSkeleton.Key, shadows v3 D8; the same result as the body it replaced: ParityGate
        ' race-skeleton-equivalence); the key and the warning stay here.
        Dim skeletonPath = RaceSkeleton.Key(_ctx.ParseRaceCanonCached(raceRec), state.IsFemale)

        Dim dictionaryKey = NameUtils.NormalizeDictionaryKeyWithMeshesPrefix(skeletonPath)
        If dictionaryKey = "" Then warnings.Add($"No skeleton path resolved for race {state.RaceFormID:X8}")
        Return dictionaryKey
    End Function

    ''' <param name="pinnedTraitsLeaf">Hoja de LVLN que esta EN PANTALLA (0 = sortear). Viaja por
    ''' parametro y NO por un campo: <see cref="ResolveNPCBaseState"/> corre bajo <c>Task.Run</c>
    ''' (MainForm:5463, :5558, :9191) y dos previews pueden resolver a la vez.</param>
    ''' <param name="pinnedInventoryLeaf">⛔ RONDA 4 (rev-10): la hoja de Inventory en pantalla. La cadena de Traits de FO4
    ''' puede pedir la hoja de la lista de Inventory (bucket anterior, punto 8) y esa lista se ancla con la hoja de SU
    ''' bucket, no con la de Traits.</param>
    Friend Function ResolveTraitsStateFromNPC(formID As UInteger, warnings As List(Of String),
                                              Optional pinnedTraitsLeaf As UInteger = 0UI,
                                              Optional pinnedInventoryLeaf As UInteger = 0UI) As MainForm.TraitsState
        Dim npc = _ctx.GetParsedNpc(formID)
        If npc Is Nothing Then Return Nothing
        Dim fuente = FuenteDelRender(npc, NPC_TemplateCategory.Traits, warnings, pinnedTraitsLeaf, pinnedInventoryLeaf)
        Return NpcStateFactory.CreateOwnTraitsState(If(fuente, npc), _ctx.PluginManager)
    End Function

    Private Function ResolveInventoryStateFromNPC(formID As UInteger, warnings As List(Of String),
                                                  Optional pinnedInventoryLeaf As UInteger = 0UI,
                                                  Optional pinnedTraitsLeaf As UInteger = 0UI) As MainForm.InventoryState
        Dim npc = _ctx.GetParsedNpc(formID)
        If npc Is Nothing Then Return Nothing
        Dim fuente = FuenteDelRender(npc, NPC_TemplateCategory.Inventory, warnings, pinnedTraitsLeaf, pinnedInventoryLeaf)
        Return NpcStateFactory.CreateOwnInventoryState(If(fuente, npc))
    End Function

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (rev-10): abre una resolucion NUEVA (cache de hojas por LVLN vacia), como la abre
    ''' <see cref="ResolveNPCBaseState"/>. Un arnes que llama a `ResolveTraitsStateFromNPC` suelto hereda la cache de la
    ''' ultima resolucion del hilo.</summary>
    Friend Sub NuevaResolucionParaArnes()
        _lvlnPickCache = New Dictionary(Of UInteger, UInteger)()
    End Sub
#End If

    ''' <summary>El ancla y el rotulo de la politica de hoja del render, POR BUCKET. Solo Traits e Inventory tienen ancla
    ''' (`LeveledLeafPin`); el resto no tiene: cache de la resolucion o sorteo.</summary>
    Private Shared Function AnclaDelBucket(bucket As NPC_TemplateCategory, pinnedTraitsLeaf As UInteger,
                                           pinnedInventoryLeaf As UInteger) As UInteger
        Select Case bucket
            Case NPC_TemplateCategory.Traits : Return pinnedTraitsLeaf
            Case NPC_TemplateCategory.Inventory : Return pinnedInventoryLeaf
            Case Else : Return 0UI
        End Select
    End Function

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
                                     warnings As List(Of String), pinnedTraitsLeaf As UInteger,
                                     pinnedInventoryLeaf As UInteger) As NPC_Data
        If Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, category) Then Return Nothing
        ' ⛔ RONDA 4 (rev-10): la politica de hoja es POR BUCKET. El pedido para la lista de un bucket ANTERIOR (FO4, punto 8)
        ' usa el ancla y el rotulo de ESE bucket; la cache por LVLN (`_lvlnPickCache`) es la misma para todos, como en el
        ' motor (`0x140309E4E`). Antes la lista de Inventory se anclaba con la hoja de Traits y los avisos decian "Traits".
        Dim hojaDe As Func(Of NPC_TemplateCategory, UInteger, UInteger) =
            Function(bucket As NPC_TemplateCategory, fid As UInteger) As UInteger
                Dim nombre = bucket.ToString()
                Dim rec = _ctx.PluginManager.GetRecord(fid)
                If rec Is Nothing Then
                    warnings.Add($"Missing {nombre} template source {fid:X8}")
                    Return 0UI
                End If
                If rec.Header.Signature = "LVLN" Then
                    Return ResolveSingleLeveledTemplate(rec, warnings, AnclaDelBucket(bucket, pinnedTraitsLeaf, pinnedInventoryLeaf), nombre,
                                                        npc, pinnedTraitsLeaf, pinnedInventoryLeaf)
                End If
                warnings.Add($"Unsupported {nombre} template source {rec.Header.Signature} [{fid:X8}]")
                Return 0UI
            End Function
        ' ⛔ El render conserva SU hoja (cacheada / anclada / sorteo: el sorteo NO se toca por decision del usuario);
        ' la firma separa lista de ilegible para la ley FO4 del bucket anterior (8-acotado).
        Dim r = NpcTemplateMaterializer.ResolverCadena(npc, category, AddressOf _ctx.GetParsedNpc,
                                                       Function(fid As UInteger) hojaDe(category, fid),
                                                       NpcTemplateHelpers.FirmaDeRecord(_ctx.PluginManager),
                                                       hojaDe)
        If r.Source IsNot Nothing Then Return r.Source
        warnings.Add($"{category} template unresolved for {NpcManagerFormat.DescribeNpc(npc)}")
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

    ''' <summary>Pick a random leaf NPC from a LVLN, using Count as weight, recursing into nested LVLNs.
    ''' Ignores Level requirements and ChanceNone for NPC leveled lists.</summary>
    ''' <remarks>Thin entry point: acquires the PluginManager records READ lock for the whole walk,
    ''' then allocates a per-resolution record-fetch memo and delegates to the recursive worker. Holding
    ''' the read lock freezes <c>AllRecords</c> against the only post-load writer (the Save read-back's
    ''' <c>MergeOverridePlugin</c>, which takes the WRITE lock) for the walk's short duration, so every
    ''' fetch — including the memoized first-seen records and the un-memoized re-fetches an unmemoized
    ''' walk would do — observes ONE consistent record set. That is what makes the memo provably
    ''' identical to an unmemoized walk even under a concurrent Save: no mid-walk record swap can occur.
    ''' Concurrent readers (the render thread's own read-locked lookups) are unaffected — only the rare
    ''' Save writer waits. Inside the body every fetch uses the lock-free <c>GetRecordNoLock</c> via
    ''' <see cref="GetRecordMemoized"/> (the read lock is already held), so there is no re-entrant lock
    ''' acquisition. The memo still collapses the redundant fetches the walk would otherwise make (every
    ''' entry re-fetched on every call; the same child records re-fetched across nested-LVLN recursion
    ''' branches; gender-filter leaves re-fetched). RNG / eligibility / weight accumulation are
    ''' untouched.</remarks>
    Friend Function PickWeightedRandomFromLVLN(lvlnFormID As UInteger, visited As HashSet(Of UInteger)) As UInteger
        Return _ctx.PluginManager.RunUnderRecordsReadLock(
            Function() PickWeightedRandomFromLVLN(lvlnFormID, visited, New Dictionary(Of UInteger, PluginRecord)()))
    End Function

    ''' <summary>Recursive worker for <see cref="PickWeightedRandomFromLVLN"/>. <paramref name="recordMemo"/>
    ''' is threaded through the whole walk (including nested-LVLN recursion) so each FormID is fetched
    ''' from the PluginManager at most once per top-level resolution. A FormID that resolves to Nothing
    ''' is cached as Nothing too, preserving the original null handling without a re-fetch.</summary>
    Private Function PickWeightedRandomFromLVLN(lvlnFormID As UInteger, visited As HashSet(Of UInteger),
                                                recordMemo As Dictionary(Of UInteger, PluginRecord)) As UInteger
        If lvlnFormID = 0UI OrElse visited.Contains(lvlnFormID) Then Return 0UI
        visited.Add(lvlnFormID)

        Dim lvln As Canon.ILvln = Nothing
        If Not _lvlnDataCache.TryGetValue(lvlnFormID, lvln) Then
            Dim lvlnRec = GetRecordMemoized(lvlnFormID, recordMemo)
            If lvlnRec Is Nothing OrElse lvlnRec.Header.Signature <> "LVLN" Then Return 0UI
            ' Este fallback re-parsea un record que la caché puede haber salteado A PROPÓSITO: el barrido de
            ' arranque excluye los LVLN que no parsean (y lo reporta). Sin el Try, un LVLN roto que un template
            ' referencie volvía a lanzar acá — o sea en tiempo de RESOLUCIÓN DE ESTADO, con el usuario mirando
            ' un NPC. Sin lista no hay leaf que elegir: se devuelve 0, que es lo mismo que una lista vacía.
            lvln = NpcTemplateHelpers.TryAbrirLvlnTolerante(lvlnRec, _ctx.PluginManager)
            ' El FALLO también se cachea. Sin esto, un LVLN roto que un template referencie se re-parsea
            ' —con su Throw + Catch + log adentro de TryAbrirLvlnTolerante— en CADA resolución de estado, o sea en cada
            ' selección de NPC que lo toque, para un resultado que ya se sabe constante. Es seguro porque
            ' `_lvlnDataCache` se vacía en el rebuild de clasificación (MainForm:4163), que es justo lo que
            ' corre cuando se recargan los plugins: si el LVLN se arregla en disco, la caché ya no existe.
            _lvlnDataCache(lvlnFormID) = lvln
        End If
        If lvln Is Nothing Then Return 0UI

        ' Build weighted list of leaf NPC FormIDs: each entry contributes Count copies
        Dim weightedLeaves As New List(Of UInteger)()

        For Each entry In lvln.LeveledListEntries
            If entry.LeveledListEntryNPC = 0UI Then Continue For
            Dim entryRec = GetRecordMemoized(entry.LeveledListEntryNPC, recordMemo)
            If entryRec Is Nothing Then Continue For

            Dim weight = Math.Max(CInt(entry.LeveledListEntryCount), 1)

            Select Case entryRec.Header.Signature
                Case "NPC_"
                    For i = 0 To weight - 1
                        weightedLeaves.Add(entry.LeveledListEntryNPC)
                    Next
                Case "LVLN"
                    ' Recurse into nested LVLN: pick from sub-list, weighted by this entry's Count
                    For i = 0 To weight - 1
                        Dim subPick = PickWeightedRandomFromLVLN(entry.LeveledListEntryNPC, New HashSet(Of UInteger)(visited), recordMemo)
                        If subPick <> 0UI Then weightedLeaves.Add(subPick)
                    Next
            End Select
        Next

        If weightedLeaves.Count = 0 Then Return 0UI

        ' Apply gender filter if set
        Dim genderFilter = _genderFilter()
        If genderFilter <> MainForm.GenderFilterMode.Random Then
            Dim filtered = weightedLeaves.Where(Function(fid)
                                                    Dim npc As NPC_Data = Nothing
                                                    If _ctx.NpcCache.TryGetValue(fid, npc) Then
                                                        Return If(genderFilter = MainForm.GenderFilterMode.Female, npc.Record.ConfigurationFlagsFemale, Not npc.Record.ConfigurationFlagsFemale)
                                                    End If
                                                    Dim npcRec = GetRecordMemoized(fid, recordMemo)
                                                    If npcRec Is Nothing OrElse npcRec.Header.Signature <> "NPC_" Then Return True
                                                    ' Vista canónica en vez del parse completo: acá sólo hace falta el espejo de
                                                    ' género de ACBS, no las otras ~70 subrecords que ParseNPC decodifica.
                                                    Dim canonNpc = Canon.CanonRecords.Npc(npcRec, _ctx.PluginManager)
                                                    If canonNpc Is Nothing Then Return True
                                                    Dim esFemale = canonNpc.ConfigurationFlagsFemale
                                                    Return If(genderFilter = MainForm.GenderFilterMode.Female, esFemale, Not esFemale)
                                                End Function).ToList()
            If filtered.Count > 0 Then weightedLeaves = filtered
        End If

        Dim picked As UInteger
        SyncLock _rngLock
            picked = weightedLeaves(_rng.Next(weightedLeaves.Count))
        End SyncLock
        Return picked
    End Function

    ''' <summary>Memoized record fetch: returns the cached record for <paramref name="formID"/> if the
    ''' walk has fetched it already, else fetches from the PluginManager and stores the result (Nothing
    ''' included). Uses the lock-free <c>GetRecordNoLock</c> because the caller (the
    ''' <see cref="PickWeightedRandomFromLVLN"/> entry point) already holds the records read lock for the
    ''' whole walk via <c>RunUnderRecordsReadLock</c> — so this returns BYTE-IDENTICALLY what the
    ''' lock-taking <c>GetRecord</c> would (same <c>AllRecords</c>, same Nothing-on-miss) minus a
    ''' redundant re-entrant lock acquisition, and every fetch in the walk sees the same writer-frozen
    ''' record set.</summary>
    Private Function GetRecordMemoized(formID As UInteger, recordMemo As Dictionary(Of UInteger, PluginRecord)) As PluginRecord
        Dim rec As PluginRecord = Nothing
        If recordMemo.TryGetValue(formID, rec) Then Return rec
        rec = _ctx.PluginManager.GetRecordNoLock(formID)
        recordMemo(formID) = rec
        Return rec
    End Function

    ''' <summary>Pick a single NPC from a LVLN for template resolution. Uses Count as weight.
    ''' Results are cached per NPC resolution to ensure consistent picks across categories.</summary>
    ''' <remarks>Precedencia: (1) el pick que YA hizo esta misma resolucion para esta lista ·
    ''' (2) la hoja que esta EN PANTALLA · (3) el sorteo ponderado de siempre.</remarks>
    Private Function ResolveSingleLeveledTemplate(lvlnRec As PluginRecord, warnings As List(Of String),
                                                  pinnedLeaf As UInteger, categoryName As String,
                                                  raiz As NPC_Data,
                                                  Optional pinnedTraitsLeaf As UInteger = 0UI,
                                                  Optional pinnedInventoryLeaf As UInteger = 0UI) As UInteger
        Dim lvlnFormID = lvlnRec.Header.FormID

        ' Check cache first — same LVLN must return same pick within one NPC resolution
        If _lvlnPickCache IsNot Nothing Then
            Dim cached As UInteger = 0UI
            If _lvlnPickCache.TryGetValue(lvlnFormID, cached) Then
                Return cached
            End If
        End If

        ' El ancla y el sorteo van DENTRO DE UNA SOLA ventana de lock de lectura: el censo de hojas y el
        ' sorteo tienen que ver el MISMO juego de records. `PickWeightedRandomFromLVLN` vuelve a entrar
        ' al lock, cosa legal porque el RWLS es recursivo (PluginManager.vb:37,
        ' LockRecursionPolicy.SupportsRecursion). Es lectura pura: no se llama a ningun camino de
        ' ESCRITURA teniendo el de lectura.
        Dim picked As UInteger = _ctx.PluginManager.RunUnderRecordsReadLock(
            Function() As UInteger
                ' ⛔ RONDA 5 (rev-19): (1) con las DOS hojas publicadas, la hoja de ESTA lista que REPRODUCE lo publicado en las
                ' dos cadenas. Es la misma sede que usa `MainForm.ResolveLvlnPick_Friend`: con anclas alcanzables el render y la
                ' app ya no pueden elegir hojas distintas (G18 R5-2).
                If pinnedTraitsLeaf <> 0UI AndAlso pinnedInventoryLeaf <> 0UI Then
                    Dim hojasC = NpcTemplateHelpers.CollectLvlnLeafNpcFormIDs(lvlnFormID, _ctx.PluginManager)
                    ' ⛔ RONDA 6 (rev-23): DENTRO de una resolucion la cache es la de ESTA resolucion, y viaja explicita.
                    ' ⛔ RONDA 6 (rev-24): la hoja se prueba sobre la cadena de la RAIZ que se esta resolviendo.
                    Dim conjunta = HojaQueReproduce(raiz, lvlnFormID, hojasC, pinnedTraitsLeaf, pinnedInventoryLeaf, _lvlnPickCache)
                    If conjunta <> 0UI Then Return conjunta
                End If
                If pinnedLeaf <> 0UI Then
                    Dim hojas = NpcTemplateHelpers.CollectLvlnLeafNpcFormIDs(lvlnFormID, _ctx.PluginManager)
                    If hojas IsNot Nothing AndAlso hojas.Count > 0 Then
                        ' (2a) la hoja en pantalla es entrada DIRECTA de esta lista. Ley identica a
                        ' MainForm.ResolveLvlnPick_Friend (:9288); `CollectLvlnLeafNpcFormIDs` ya devuelve
                        ' el conjunto APLANADO (NpcTemplateHelpers.vb:74-75 recursa en las anidadas), asi
                        ' que las LVLN anidadas entran aca.
                        If hojas.Contains(pinnedLeaf) Then Return pinnedLeaf
                        ' (2b) la hoja en pantalla es el TERMINAL de la cadena Use-Traits de alguna hoja
                        ' de esta lista (LVLN -> hoja B -> Use Traits -> C). Sin esto el ancla se degrada
                        ' en silencio al sorteo en 69 NPC de FO4 y 235 de SSE — MEDIDO. Es EXACTO porque
                        ' ese tramo es DETERMINISTA: en el corpus NINGUNA cadena de Traits encadena dos
                        ' LVLN (hops max = 1 en los dos juegos).
                        ' Se devuelve la hoja B y NO el terminal C: el terminal iria al `_lvlnPickCache` y
                        ' la cadena de Inventory que comparta la lista se llevaria el actor equivocado.
                        ' ⛔ POR CATEGORIA: el terminal se camina por el bit de ESA cadena. Aca decia "SOLO
                        ' para Traits", y era correcto mientras Inventory no tenia ancla; desde que la tiene,
                        ' sin esta rama su hoja se degradaba al sorteo exactamente en el mismo caso. Caminar el
                        ' bit de Traits para Inventory SI seria buscar en la cadena equivocada.
                        ' ⛔ El "es EXACTO porque hops max = 1" de arriba esta MEDIDO para Traits y NO para
                        ' Inventory. Igual es seguro: `TerminalDe` se RINDE (0) al cruzar una lista o un ciclo,
                        ' asi que nunca elige mal -- a lo sumo no encuentra y cae al sorteo.
                        Dim cat As NPC_TemplateCategory
                        Dim conTerminal = True
                        If categoryName = "Traits" Then
                            cat = NPC_TemplateCategory.Traits
                        ElseIf categoryName = "Inventory" Then
                            cat = NPC_TemplateCategory.Inventory
                        Else
                            conTerminal = False
                        End If
                        If conTerminal Then
                            For Each hoja In hojas
                                If TerminalDe(hoja, cat, _lvlnPickCache) = pinnedLeaf Then Return hoja
                            Next
                        End If
                    End If
                End If
                ' (3) sin ancla utilizable: el sorteo de siempre, intacto.
                Return PickWeightedRandomFromLVLN(lvlnFormID, New HashSet(Of UInteger)())
            End Function)

        If picked = 0UI Then
            warnings.Add($"Leveled template {NpcManagerFormat.DescribeRecord(lvlnRec)} has no usable entries")
            Return 0UI
        End If

        If _lvlnPickCache IsNot Nothing Then _lvlnPickCache(lvlnFormID) = picked
        Return picked
    End Function

    ''' <summary>Final de la cadena "Use Traits" de <paramref name="formID"/> SIN pasar por ninguna LVLN
    ''' (si aparece una, se rinde y devuelve 0: no se sortea aca). Solo lo usa el paso (2b) de
    ''' <see cref="ResolveSingleLeveledTemplate"/>. Corre con el lock de lectura YA TOMADO — por eso usa
    ''' <c>GetRecordNoLock</c>, igual que el resto del walk.</summary>
    Private Function TerminalDeTraits(formID As UInteger, cacheDeHojas As Dictionary(Of UInteger, UInteger)) As UInteger
        Return TerminalDe(formID, NPC_TemplateCategory.Traits, cacheDeHojas)
    End Function

    ''' <summary>Final de la cadena de <paramref name="category"/> SIN pasar por ninguna LVLN. Una sola ley para
    ''' las dos cadenas que tienen ancla; `TerminalDeTraits` queda como su caso Traits.
    ''' <para>⛔⛔ POR LA SEDE UNICA (punto 11). Aca habia otro caminante con su propio tope de 32 pasos y su
    ''' propia regla de puntero muerto. Ahora camina `NpcTemplateMaterializer.ResolverCadena` SIN hoja: el
    ''' resolvedor de hoja que se le pasa solo ANOTA que la cadena pidio una (lista o record ilegible), y en ese
    ''' caso se rinde con 0 como antes -- aca no se sortea, y rendirse nunca elige mal: cae al sorteo.</para>
    ''' <para>⛔⛔ RONDA 6 (rev-23): <paramref name="cacheDeHojas"/> es EXPLICITA. Antes se leia `_lvlnPickCache`, que es
    ''' <c>ThreadStatic</c> y queda viva despues de cada resolucion: una llamada PUBLICA (fuera de una resolucion, p. ej.
    ''' `MainForm.ResolveLvlnPick_Friend`) contestaba con las hojas que habia sorteado OTRO NPC en ese hilo. Dentro de una
    ''' resolucion se pasa la de esa resolucion; fuera, una vacia.</para></summary>
    Private Function TerminalDe(formID As UInteger, category As NPC_TemplateCategory,
                                cacheDeHojas As Dictionary(Of UInteger, UInteger)) As UInteger
        Dim npc = _ctx.GetParsedNpc(formID)
        If npc Is Nothing Then Return 0UI
        If Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, category) Then Return formID
        Dim pidioHoja = False
        ' ⛔ RONDA 4 (rev-10): solo una lista de ESTA cadena la rinde. La lista de un bucket ANTERIOR (FO4, punto 8) se
        ' contesta con la politica de ESE bucket SIN sortear ni anclar: la hoja que esta resolucion ya eligio para esa LVLN
        ' (cache compartida entre buckets, `0x140309E4E`). Antes marcaba `pidioHoja` y devolvia 0 aunque la cadena de
        ' Traits no pasara por ninguna lista.
        ' ⛔ RONDA 5 (rev-19): si la cache NO tiene hoja para esa lista, se RINDE (`pidioHoja`), no contesta "ninguna": sin
        ' la hoja, que el bucket anterior aporte o no origen depende de un sorteo que esta resolucion todavia no hizo.
        Dim r = NpcTemplateMaterializer.ResolverCadena(npc, category, AddressOf _ctx.GetParsedNpc,
                                                       Function(lista As UInteger) As UInteger
                                                           pidioHoja = True
                                                           Return 0UI
                                                       End Function,
                                                       NpcTemplateHelpers.FirmaDeRecord(_ctx.PluginManager),
                                                       Function(bucket As NPC_TemplateCategory, lista As UInteger) As UInteger
                                                           If bucket = category Then
                                                               pidioHoja = True
                                                               Return 0UI
                                                           End If
                                                           Dim cacheada As UInteger = 0UI
                                                           If cacheDeHojas IsNot Nothing AndAlso cacheDeHojas.TryGetValue(lista, cacheada) Then
                                                               Return cacheada
                                                           End If
                                                           ' ⛔ RONDA 5 (rev-19): SIN hoja cacheada para la lista del bucket anterior, la
                                                           ' respuesta dependeria de un sorteo que esta resolucion todavia no hizo. El
                                                           ' contrato de (2b) es rendirse (0) ante lo que no es determinista: nunca elige
                                                           ' mal, a lo sumo cae al sorteo.
                                                           pidioHoja = True
                                                           Return 0UI
                                                       End Function)
        If pidioHoja Then Return 0UI
        If r.Source IsNot Nothing Then Return r.Source.FormID
        ' Bit sin puntero en el propio NPC (y, en FO4, sin bucket anterior): sus datos son los suyos.
        If r.Outcome = NpcTemplateMaterializer.MaterializeOutcome.NoSourceToLose Then Return formID
        Return 0UI
    End Function

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (rev-10): <see cref="TerminalDe"/> dentro de una resolucion cuya cache de hojas por
    ''' LVLN es <paramref name="cacheDeLaResolucion"/> (la que `ResolveSingleLeveledTemplate` ya lleno).</summary>
    Friend Function TerminalDeParaArnes(formID As UInteger, category As NPC_TemplateCategory,
                                        cacheDeLaResolucion As Dictionary(Of UInteger, UInteger)) As UInteger
        ' ⛔ RONDA 6 (rev-23): la cache viaja por parametro; esta costura ya no pisa la del hilo.
        Return _ctx.PluginManager.RunUnderRecordsReadLock(Function() TerminalDe(formID, category, cacheDeLaResolucion))
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 6, rev-23): COPIA de la cache de hojas por LVLN que dejo en este hilo la ultima
    ''' resolucion (Nothing si no hubo). Solo para que un testigo compruebe que la sembro.</summary>
    Friend Function HojasDelHiloParaArnes() As Dictionary(Of UInteger, UInteger)
        If _lvlnPickCache Is Nothing Then Return Nothing
        Return New Dictionary(Of UInteger, UInteger)(_lvlnPickCache)
    End Function
#End If

    ''' <summary>Costura Friend de <see cref="TerminalDeTraits"/> para
    ''' <c>MainForm.ResolveLvlnPick_Friend</c>: la ley del ancla vive en UN solo sitio y el Save la
    ''' CONSUME, no la re-escribe. Toma el lock de lectura porque, a diferencia del llamador interno,
    ''' aca no esta tomado.
    ''' <para>⛔ RONDA 6 (rev-23): corre FUERA de toda resolucion, asi que con una cache EXPLICITA VACIA: nunca con la
    ''' que dejo en el hilo la resolucion de otro NPC.</para></summary>
    Friend Function TerminalDeTraitsPublico(formID As UInteger) As UInteger
        Dim sinResolucion As New Dictionary(Of UInteger, UInteger)()
        Return _ctx.PluginManager.RunUnderRecordsReadLock(Function() TerminalDeTraits(formID, sinResolucion))
    End Function

    ''' <summary>⛔⛔ RONDA 5 (rev-19): LA SEDE UNICA del ancla CONJUNTA. De <paramref name="hojas"/> (las de una lista), la
    ''' que reproduce lo publicado en las DOS cadenas con ancla: su terminal de Traits es <paramref name="traitsPublicado"/> y
    ''' su terminal de Inventory es <paramref name="inventoryPublicado"/>. Prefiere una hoja que ES una de las publicadas;
    ''' si no, la primera que reproduce. 0 = ninguna (o falta una de las dos), y el llamador sigue con su ancla por cadena.
    ''' <para>Por que: un estado publicado guarda el TERMINAL de cada cadena, no la hoja; la hoja es UNA por lista y la
    ''' comparten los buckets (`0x140309E4E`). Anclar con una sola cadena elige mal cuando la hoja hereda la otra de otra
    ''' entrada de la misma lista: medido en FO4 (G18 R5-2) el render anclando por bucket no reproducia lo publicado en 1035
    ''' de 1808 estados y la app, Traits primero, en 124.</para>
    ''' <para>⛔⛔ RONDA 6 (rev-24): LA HOJA SE PRUEBA SOBRE LA CADENA DE LA RAIZ, y solo en las cadenas que PASAN por la
    ''' lista. Antes se exigia `TerminalDe(hoja, c) = publicado` en las DOS cadenas, y eso supone que las dos pasan por
    ''' ESTA lista. Medido sobre raices reales (G18 R6-3): una raiz que no hereda Traits (publicado = ella misma) o cuya
    ''' cadena de Traits va por otro lado nunca encontraba hoja, y la app caia a Traits-luego-Inventory: 409 estados de SSE
    ''' y 75 de FO4 publicaban un atuendo y la app materializaba otro. Ahora, para cada cadena c de la raiz: si con
    ''' lista -> hoja la cadena no pide esta lista, c no restringe; si la pide, la fuente tiene que ser la publicada; si
    ''' ademas pide OTRA lista sin hoja en la cache, no se puede decidir y la hoja no se elige (se rinde, como (2b)). Una
    ''' hoja vale si ninguna cadena falla y al menos una la restringe; ninguna restringe = 0 (no es asunto del ancla).</para>
    ''' <para>Corre con el lock de lectura ya tomado.</para></summary>
    Private Function HojaQueReproduce(raiz As NPC_Data, lista As UInteger, hojas As List(Of UInteger),
                                      traitsPublicado As UInteger, inventoryPublicado As UInteger,
                                      cacheDeHojas As Dictionary(Of UInteger, UInteger),
                                      Optional supuestas As Dictionary(Of UInteger, UInteger) = Nothing) As UInteger
#If DEBUG Then
        LlamadasHojaQueReproduceParaArnes += 1
#End If
        If raiz Is Nothing OrElse raiz.Record Is Nothing OrElse hojas Is Nothing OrElse hojas.Count = 0 OrElse
           traitsPublicado = 0UI OrElse inventoryPublicado = 0UI Then Return 0UI
        Dim reproduce = Function(h As UInteger) As Boolean
                            Dim t = CadenaConHoja(raiz, lista, h, NPC_TemplateCategory.Traits, traitsPublicado, inventoryPublicado, cacheDeHojas, supuestas)
                            If t = ResultadoDeCadena.Falla Then Return False
                            Dim i = CadenaConHoja(raiz, lista, h, NPC_TemplateCategory.Inventory, traitsPublicado, inventoryPublicado, cacheDeHojas, supuestas)
                            If i = ResultadoDeCadena.Falla Then Return False
                            Return t = ResultadoDeCadena.Cumple OrElse i = ResultadoDeCadena.Cumple
                        End Function
        For Each preferida In {traitsPublicado, inventoryPublicado}
            If hojas.Contains(preferida) AndAlso reproduce(preferida) Then Return preferida
        Next
        For Each h In hojas
            If reproduce(h) Then Return h
        Next
        Return 0UI
    End Function

    Private Enum ResultadoDeCadena
        NoRestringe
        Cumple
        Falla
    End Enum

    ''' <summary>La cadena <paramref name="category"/> de <paramref name="raiz"/> por la SEDE (`ResolverCadena`) con
    ''' <paramref name="lista"/> -> <paramref name="hoja"/>: si no pide la lista, no restringe; si la pide, cumple cuando su
    ''' fuente es la publicada de esa categoria. OTRA lista: la hoja de <paramref name="cacheDeHojas"/> (la de la
    ''' resolucion en curso); si no esta, la supuesta por una prueba de mas afuera; si tampoco, la que reproduce lo publicado
    ''' en ESA lista por esta misma ley con (esta lista -> esta hoja) supuesta (la hoja es una por lista, `0x140309E4E`;
    ''' termina porque cada nivel supone una lista mas); si no hay ninguna, falla (no se decide sobre un sorteo que no se
    ''' hizo). Una raiz que no hereda la categoria no la pide.</summary>
    Private Function CadenaConHoja(raiz As NPC_Data, lista As UInteger, hoja As UInteger, category As NPC_TemplateCategory,
                                   traitsPublicado As UInteger, inventoryPublicado As UInteger,
                                   cacheDeHojas As Dictionary(Of UInteger, UInteger),
                                   supuestas As Dictionary(Of UInteger, UInteger)) As ResultadoDeCadena
#If DEBUG Then
        LlamadasCadenaConHojaParaArnes += 1
#End If
        If Not NpcTemplateHelpers.HasTemplateFlag(raiz.Record.ConfigurationTemplateFlags, category) Then Return ResultadoDeCadena.NoRestringe
        Dim publicado = If(category = NPC_TemplateCategory.Traits, traitsPublicado, inventoryPublicado)
        Dim pidioLista = False
        Dim sinHojaEnOtra = False
        Dim pick = Function(l As UInteger) As UInteger
                       If l = lista Then
                           pidioLista = True
                           Return hoja
                       End If
                       Dim ya As UInteger = 0UI
                       If supuestas IsNot Nothing AndAlso supuestas.TryGetValue(l, ya) Then Return ya
                       If cacheDeHojas IsNot Nothing AndAlso cacheDeHojas.TryGetValue(l, ya) Then Return ya
                       Dim conEsta = If(supuestas Is Nothing, New Dictionary(Of UInteger, UInteger), New Dictionary(Of UInteger, UInteger)(supuestas))
                       conEsta(lista) = hoja
                       Dim otra = HojaQueReproduce(raiz, l, NpcTemplateHelpers.CollectLvlnLeafNpcFormIDs(l, _ctx.PluginManager),
                                                   traitsPublicado, inventoryPublicado, cacheDeHojas, conEsta)
                       If otra = 0UI Then sinHojaEnOtra = True
                       Return otra
                   End Function
        Dim r = NpcTemplateMaterializer.ResolverCadena(raiz, category, AddressOf _ctx.GetParsedNpc, pick,
                                                       NpcTemplateHelpers.FirmaDeRecord(_ctx.PluginManager),
                                                       Function(bucket As NPC_TemplateCategory, l As UInteger) pick(l))
        If Not pidioLista Then Return ResultadoDeCadena.NoRestringe
        If sinHojaEnOtra Then Return ResultadoDeCadena.Falla
        Return If(r.Source IsNot Nothing AndAlso r.Source.FormID = publicado, ResultadoDeCadena.Cumple, ResultadoDeCadena.Falla)
    End Function

    ''' <summary>Costura Friend de <see cref="HojaQueReproduce"/> para <c>MainForm.ResolveLvlnPick_Friend</c> (toma el lock).
    ''' <para>⛔ RONDA 6 (rev-23): FUERA de toda resolucion ⇒ cache EXPLICITA VACIA, nunca la del hilo.</para></summary>
    Friend Function HojaQueReproducePublico(raizFormID As UInteger, lista As UInteger, traitsPublicado As UInteger,
                                            inventoryPublicado As UInteger) As UInteger
#If DEBUG Then
        LlamadasHojaQueReproducePublicoParaArnes += 1
#End If
#If DEBUG Then
        If LlamadasHojaQueReproducePublicoPorClaveParaArnes IsNot Nothing Then
            Dim n As Integer
            LlamadasHojaQueReproducePublicoPorClaveParaArnes.TryGetValue((raizFormID, lista), n)
            LlamadasHojaQueReproducePublicoPorClaveParaArnes((raizFormID, lista)) = n + 1
        End If
#End If
        Dim sinResolucion As New Dictionary(Of UInteger, UInteger)()
        Return _ctx.PluginManager.RunUnderRecordsReadLock(
            Function() HojaQueReproduce(_ctx.GetParsedNpc(raizFormID), lista,
                                        NpcTemplateHelpers.CollectLvlnLeafNpcFormIDs(lista, _ctx.PluginManager),
                                        traitsPublicado, inventoryPublicado, sinResolucion))
    End Function

#If DEBUG Then
    ''' <summary>⛔ Contadores de arnes (RONDA 8, rev-26): llamadas a <see cref="HojaQueReproducePublico"/>, a
    ''' <see cref="HojaQueReproduce"/> (con su recursion) y a <see cref="CadenaConHoja"/> (una `ResolverCadena` cada una).
    ''' Solo los lee y los pone en cero un arnes (`EstadoAbGate --costo-panel`); la app no los consulta.</summary>
    Friend LlamadasHojaQueReproducePublicoParaArnes As Long = 0L
#End If
#If DEBUG Then
    Friend LlamadasHojaQueReproduceParaArnes As Long = 0L
#End If
#If DEBUG Then
    Friend LlamadasCadenaConHojaParaArnes As Long = 0L
#End If
#If DEBUG Then
    ''' <summary>⛔ Contador de arnes (RONDA 9): llamadas a <see cref="HojaQueReproducePublico"/> por (raiz, lista). Nothing =
    ''' no se cuenta (la app). Lo engancha y lo vacia `EstadoAbGate --memoria-hoja` / `--costo-panel`.</summary>
    Friend LlamadasHojaQueReproducePublicoPorClaveParaArnes As Dictionary(Of (Raiz As UInteger, Lista As UInteger), Integer) = Nothing
#End If

End Class
