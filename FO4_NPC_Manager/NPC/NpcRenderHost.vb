Imports System.Windows.Forms
Imports System.Diagnostics
Imports FO4_Base_Library

''' <summary>Per-PreviewControl bag of render-pipeline state for an NPC preview. Holds the
''' "Last*" snapshots produced by a render (skeleton instance, ARMA-cloned skeletons, sculpt
''' deltas, the shape→skeleton resolver map, the resolver result and the visual state itself),
''' the deferred face-tint polling timer + its state/attempts counter, and the GPU/CPU caches
''' used by the live tint compositor (FaceTintTextureCache).
'''
''' MainForm owns one instance of this for its main preview. EditFace_Form / EditBody_Form
''' will own their own instance for the embedded preview inside the editor (a future phase
''' wires that up). The split lets each preview keep its own per-render snapshots and tint
''' state so a render in the editor cannot stomp the main form's "Last*" fields and vice
''' versa.
''' </summary>
'''
''' <remarks>
''' This class deliberately does NOT know about <c>Form</c> or <c>MainForm</c>. It receives a
''' <see cref="PreviewControl"/> via the constructor and exposes plain properties. That makes
''' it testable in isolation (instantiate with a stub PreviewControl, verify dirty-flag and
''' tint-deferral semantics without spinning up a Form).
'''
''' Thread-safety: every consumer is expected to run on the UI thread. Properties are not
''' synchronized. The pending-tint timer is a <c>Windows.Forms.Timer</c> which always
''' marshals its <c>Tick</c> back to the UI thread by definition.
'''
''' Disposal: <see cref="Dispose"/> stops and disposes the timer, releases reference fields
''' so any large skeleton / resolver graphs become eligible for GC, and clears the GPU /
''' caches. The hosted <see cref="PreviewControl"/> itself is NOT disposed here —
''' its lifetime is owned by the host Form (MainForm or editor).
''' </remarks>
Friend Class NpcRenderHost
    Implements IDisposable

    ''' <summary>The preview control this host drives. Set once in the constructor; never
    ''' reassigned. Disposed by the owning Form, not by this class.</summary>
    Public ReadOnly Property PreviewCtl As PreviewControl

    ' S6 D14: el preview dibuja los dos pools de overlays de skee (normal y magic, ... [SOvl{n}]) en toda vista. La plantilla del pool
    ' magic trae un BSEffectShaderPropertyFloatController de la Alpha (ACTIVE + CYCLE_REVERSE), pero en la capa no corre: la capa es una
    ' BSTriShape nueva sin el bit 18 que pone PostLinkObject (0x140EFCB70), y 0x140EFC7A0 no actualiza ninguna property sin el (en el juego,
    ' 21-ago-2026: la capa magic aparece de una vez y fija). Ver SseOverlayCompositor.IsSpellOverlayNodeName.

    ''' <summary>State of the most recently rendered NPC variant. Used by the bone/vertex
    ''' morph checkbox handlers and editor live-edit refreshes to rebuild a single pipeline
    ''' stage without re-running the full preview resolution.</summary>
    Public Property LastRenderedState As MainForm.NPCVisualState = Nothing

    ''' <summary>Resolver result of the most recently rendered NPC: shapes list, skeleton
    ''' key, mesh dictionary keys, chargen / race-morph TRI paths, ARMA sculpt data, etc.
    ''' Reused by partial-refresh paths that don't need to re-resolve from records.</summary>
    Public Property LastRenderData As MainForm.PreviewResolutionResult = Nothing
    ''' <summary>Servicio de head-bake del último render (Nothing con el gate OFF). Vive acá y no en una
    ''' local de <c>BuildRenderPlan</c> porque lo necesitan los SEIS sitios que reconstruyen el composite de
    ''' morphs — es lo que les permite filtrar los canales de posición de las shapes gateadas sin volver a
    ''' armar el servicio.</summary>
    Public Property LastHeadBakeService As HeadBakeService = Nothing

    ''' <summary>SkeletonInstance built per NPC during the last render. Reused by the
    ''' pose-toggle handlers and the diagnostic harness so they read from the same skeleton
    ''' the render is using (no singleton dependency).</summary>
    Public Property LastSkeletonInstance As SkeletonInstance = Nothing

    ''' <summary>Shape→SkeletonInstance map handed to MultiInstanceSkeletonResolver. The
    ''' resolver holds this by reference (IReadOnlyDictionary), so mutating entries here is
    ''' observed by the render pipeline on the next Pose dirty pass — without rebuilding the
    ''' resolver. (pre-S7 paso 11: no per-ARMA skeletons any more; the sculpt is each shape's scale array.)</summary>
    Public Property LastShapeToSkel As Dictionary(Of IRenderableShape, SkeletonInstance) = Nothing

    ''' <summary>Morph names available in the chargen TRI loaded for the face shape on the last
    ''' render. Used by EditFace_Form to filter slider/preset UI to only entries the engine
    ''' can actually apply: vanilla data is inconsistent (e.g. HumanChildRace.MorphValues
    ''' declares Brow/Chin sliders but the HDPT points at BaseFemaleHeadChargen.tri which only
    ''' has EyesFeature/LipFeature names). Hiding sliders whose MSM0/MSM1 isn't in this set
    ''' replicates engine in-game behavior — silently no-op on missing morphs.
    ''' Empty = no TRI was loaded for this NPC's face (editor falls back to "show all" so the
    ''' user isn't blocked when LastRenderData hasn't been published yet).</summary>
    Public Property LastFaceTriMorphNames As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

    ''' <summary>Process-lifetime cache of decoded DDS → GL textures keyed by the same
    ''' normalized "textures\..." path used by the MainForm's tint-bytes cache. Lives here
    ''' (per-host) because the entries hold GL texture IDs that the compositor would
    ''' otherwise allocate-and-delete every call.</summary>
    Public Property TintGpuCache As New FaceTintTextureCache()

    ''' <summary>ESPEJO CPU EXACTO de <see cref="TintGpuCache"/>: decodes de DDS (source D/N/S de la cara +
    ''' cada capa de tint + cada mascara de region-swap) reusados entre composes, con la MISMA vida per-NPC
    ''' que el cache GL (lo limpia <c>ClearFaceTintCaches</c> al cambiar de NPC raiz y este Dispose).
    ''' <para><b>Por que existe.</b> Con el flag de camara en CPU el render compone la cara por
    ''' <c>FaceTintCpuCompositor.ComposeCpuPipeline</c>, y ese camino armaba un diccionario de decode NUEVO en
    ''' CADA llamada. O sea: cada refresh de edicion viva (cada slider, cada color del editor de cara) volvia a
    ''' decodificar por DirectXTex el juego COMPLETO de DDS, mientras el camino GPU las tenia residentes en
    ''' <c>TintGpuCache</c> desde el primer compose. Era la asimetria que hacia que el modo CPU se sintiera mas
    ''' lento que el bake — el bake batch SI amortiza sus decodes (<c>BeginBatchDecodeCache</c>).</para>
    ''' <para>No puede cambiar un byte de la salida: lo que guarda es funcion PURA de (bytes del DDS, tamaño
    ''' destino) — es exactamente lo que devuelve <c>DecodeDds</c>. Sin cache se recalcula el MISMO valor.</para>
    ''' ConcurrentDictionary por el mismo motivo que <c>BatchDecodeCache</c>: durante un bake batch la bomba
    ''' de mensajes sigue viva y un WM_PAINT puede entrar al render (hilo UI) mientras el bake corre en el
    ''' ThreadPool. Son caches distintos, pero el patron de acceso concurrente es el mismo.</summary>
    Public Property TintCpuDecodeCache As New System.Collections.Concurrent.ConcurrentDictionary(Of String, FaceTintCpuCompositor.DecodedTex)(StringComparer.OrdinalIgnoreCase)

    ''' <summary>Per-host FaceTintCompositor state (shader programs, fullscreen quad VAO/VBO,
    ''' uniform locations). GL handles are per-context; with multiple PreviewControls (MainForm
    ''' + each editor) each owns its own context, so each owns its own compositor state.
    ''' Disposed (program/VAO/VBO deleted) in <see cref="Dispose"/>.</summary>
    Public Property CompositorState As New FaceTintCompositorState()

    ''' <summary>When True, <c>CollectMeshCandidates</c> skips Skin and Outfit collection
    ''' entirely — only HeadParts enter the pipeline. Same mechanism MainForm's "Only Face"
    ''' PreviewMode uses. EditFace_Form sets this True on its host so the embedded preview
    ''' shows just the head (no body, no outfit, no headwear). MainForm leaves it False and
    ''' selects the mode via its ComboBox; the consumer side merges both.</summary>
    Public Property OnlyFaceCollect As Boolean = False

    ''' <summary>When True, <c>CollectMeshCandidates</c> collects ONLY the outfit (skips Skin, HeadParts
    ''' and robot chunks) while still building the posed/weighted skeleton. The Edit Outfit picker sets
    ''' this for its "selected piece only" preview: the throwaway draft holds the single piece, so the
    ''' render shows just that piece skinned to the real body skeleton — no wasted skinning of body/head
    ''' that the old RenderBody=False only hid post-collection.</summary>
    Public Property OnlyOutfitCollect As Boolean = False

    ''' <summary>PREVIEW-ONLY escape hatch for the ARMA editor's "Only Model" scope: the ARMA with this FormID
    ''' is collected even when its RNAM / AdditionalRaces don't cover the preview actor's race (the engine rule
    ''' that <c>EquipResolver.ArmaMatchesRace</c> enforces). Without it, editing an ARMA authored for another
    ''' race renders NOTHING — the collector drops it before any mesh is loaded, so the user can't see the model
    ''' they're editing. "Only Model" already renders a synthetic ARMO/OTFT that no engine ever sees, so the
    ''' bypass changes nothing an actor would actually wear; the engine-faithful scopes ("Full armor" / "Full
    ''' Outfit") never set this and stay strictly filtered. 0 (default, every non-editor host) = no bypass.
    ''' Same rule in both games — the race match is not game-gated.</summary>
    Public Property RaceFilterBypassArmaFormID As UInteger = 0UI

    ''' <summary>Preview-only gender override for the ARMA/ARMO editors' "Show other gender" toggle.
    ''' Nothing = render the NPC's own gender (default, main render path). True/False = force the preview
    ''' to a DEFAULT actor of that gender for the NPC's race (True=female, False=male) — NOT the source NPC
    ''' flipped: <see cref="NpcStateResolver.ResolveNPCBaseState"/> wipes the source NPC's gender-specific
    ''' identity (head parts, face texture, hair color, skin, body weights) so <c>ApplyRaceFallbacks</c>
    ''' repopulates them from the RACE defaults for the target gender, and gender-specific face morphs
    ''' (chargen MSDK/MSDV + FMRS face bones) + the NPC FaceGen head are suppressed downstream. Body mesh
    ''' (MOD2/MOD3), skin TXST (NAM0/NAM1), material swaps (MO2S/MO3S), skeleton, height and body-weight
    ''' bone-scaling all follow the flipped <c>state.IsFemale</c>. Host-scoped so the main render (Nothing)
    ''' is completely inert.</summary>
    Public Property PreviewGenderOverride As Boolean?

    ''' <summary>Current NPC visual state being previewed (without outfit — outfit applied
    ''' on-demand from combo). The Save / Copy snapshot reads from this; the render reads
    ''' from <see cref="LastRenderedState"/>. Sync between them is the responsibility of
    ''' code paths that mutate state outside the overlay preset (e.g. MWGT live edit).</summary>
    Public Property CurrentBaseState As MainForm.NPCVisualState = Nothing

    ''' <summary>Escribe la MISMA mutacion en las DOS caches de estado del host.
    ''' <para>⛔ Nace porque la doble cache no tenia dueno: de los cuatro fast paths que mutan estado fuera
    ''' del overlay, TRES escribian solo <see cref="LastRenderedState"/> y el unico que hacia las dos lo tenia
    ''' escrito a mano. Y <see cref="CurrentBaseState"/> es la PREFERIDA -- <c>MainForm</c> hace
    ''' <c>If(CurrentBaseState, LastRenderedState)</c> en tres sitios y la clona en un cuarto -- asi que
    ''' escribir una sola hace que el gesto se VEA y despues vuelva solo al valor anterior.</para>
    ''' <para>⛔⛔ <paramref name="host"/> es OBLIGATORIO: sin Optional y sin caida a un proveedor. No son dos
    ''' caches, son DOS HOSTS por dos caches -- el del MainForm y el del editor -- y los fast paths corren sobre
    ''' el DEL EDITOR. El arbol ya tiene tres cicatrices de equivocarse de host, con el comentario escrito en
    ''' cada una; una primitiva que nace para darle dueno a la doble cache no puede nacer con ese defecto.</para>
    ''' <para>Una cache en Nothing se saltea: es "todavia no hay estado", no un error.</para></summary>
    Friend Shared Sub EscribirEnLasDosCaches(host As NpcRenderHost, escribir As Action(Of MainForm.NPCVisualState))
        If host Is Nothing OrElse escribir Is Nothing Then Return
        If host.LastRenderedState IsNot Nothing Then escribir(host.LastRenderedState)
        If host.CurrentBaseState IsNot Nothing Then escribir(host.CurrentBaseState)
    End Sub

    ''' <summary>Render-pipeline boolean knobs. Replaces direct <c>CheckBox*.Checked</c> reads
    ''' inside the pipeline so a render can be requested with a specific configuration regardless
    ''' of which UI surface drives it. The owning Form is responsible for refreshing this snapshot
    ''' (e.g. <c>RenderToggles.FromMainCheckBoxes(Me)</c>) before requesting a render or in each
    ''' CheckedChanged handler. Default ctor produces all-True except RenderGore=False, which is
    ''' a safe baseline for tests / pre-UI-load renders — see RenderToggles.vb for the field
    ''' defaults.</summary>
    Public Property Toggles As RenderToggles = New RenderToggles()

    ''' <summary>Per-NPC LooksMenu preset overlay dict. Stored as a REFERENCE handed in by the
    ''' owning Form (MainForm owns the canonical instance); editor hosts share the same reference
    ''' so live edits inside a modal write through to the same dict the MainForm will re-resolve
    ''' from after OK. Never assigned here — the owner sets it after constructing the host.</summary>
    Public Property AppliedPresets As Dictionary(Of UInteger, FO4_NPC_Manager.LooksmenuLoader.LooksmenuPreset) = Nothing

    ''' <summary>Outfit combo entries sampled for THIS host's last render (Default + optional Sleep,
    ''' each carrying one LVLI realization). Non-main hosts (editor / outfit picker) render the Default
    ''' entry from here, so an editor/picker render never reads or mutates the MainForm-global
    ''' <c>_currentOutfitEntries</c> + outfit combo. Nothing for the main host, which keeps using
    ''' <c>_currentOutfitEntries</c> + <c>ComboBoxOutfit</c>.</summary>
    Public Property OutfitEntries As List(Of MainForm.OutfitComboEntry) = Nothing

    ''' <summary>Out-of-band outfit override for a WYSIWYG preview (Edit Outfit picker), applied in
    ''' <c>ResolveNPCBaseState</c> on top of the overlay-derived outfit. Host-scoped: it NEVER writes
    ''' the shared <see cref="AppliedPresets"/> / MainForm <c>_appliedPresets</c>, so browsing outfits
    ''' in the picker leaves the main render's committed state untouched. Honoured only when
    ''' <see cref="OutfitPreviewActive"/> is True (the main host leaves it False, so the main render path
    ''' is inert). Value: Nothing → raw record DOFT · Some(0) → naked · Some(fid) → OTFT / draft.</summary>
    ''' <summary>Head parts EXTRA que este host suma al estado, sólo para previsualizar.
    ''' <para>⛔⛔ Existe porque <see cref="AppliedPresets"/> NO sirve para esto: el
    ''' <c>NpcStateResolver</c> recibe el diccionario de presets de <c>MainForm</c> POR REFERENCIA en su
    ''' constructor y resuelve el estado con <b>ese</b>, no con el del host. Pasarle una copia por el
    ''' host no hace nada — el editor de head parts lo hacía y su preview «sobre el actor» salía vacío.</para>
    ''' <para>Alcance: igual que <see cref="OutfitPreviewOverride"/>, se aplica AL FINAL y sólo al host
    ''' que se está renderizando, así que NUNCA toca el overlay compartido: cancelar el editor no puede
    ''' dejarle el head part puesto al NPC. Inerte en el host principal (Nothing o vacía).</para></summary>
    Public Property PreviewExtraHeadPartFormIDs As List(Of UInteger) = Nothing

    Public Property OutfitPreviewActive As Boolean = False
    Public Property OutfitPreviewOverride As UInteger?

    ''' <summary>The power armor candidate of «Edit Outfit»'s preview, host-scoped like <see cref="OutfitPreviewOverride"/>: read by
    ''' <c>MainForm.MuebleSinLaCasilla</c> in the place of the session's edit; SinTocar = the NPC's own stand. Nothing (the main host, the
    ''' other editors) = the NPC's, with the session's edit.</summary>
    Friend Property PowerArmorPreview As (Edicion As MainForm.EdicionDeServoarmadura, Mueble As UInteger)? = Nothing

    ''' <summary>One-shot construction. The PreviewControl must already be created and
    ''' attached to its parent panel; this class does not own its lifetime.</summary>
    Public Sub New(previewCtl As PreviewControl)
        _PreviewCtl = previewCtl
    End Sub

    ''' <summary>Aplica RenderHide a cada mesh según su categoría y el estado de los toggles
    ''' independientes (CheckBoxRenderArmor, CheckBoxRenderUnderarmor). NO re-resuelve candidates
    ''' ni recarga NIFs — sólo flip del flag y refresh GL.</summary>
    ''' <summary>The attach list of the CURRENT render (skin first, then the worn items the toggles show), the
    ''' input of NpcMeshCollector.TablaDeDuenosPorSlot. One place: ApplyRenderToggleVisibility and the overlay
    ''' slot selection (AplicarSlotDeOverlays) both read it.</summary>
    Friend Class AdjuntosDelRender
        Public GroupSlots As Dictionary(Of Integer, UInteger)
        Public Adjuntos As List(Of NpcMeshCollector.AdjuntoDeBiped)
        Public CandidatosDeLaArma As Dictionary(Of UInteger, List(Of (Armo As UInteger, Cand As MainForm.MeshCandidate)))
    End Class

    ''' <summary>What a worn garment covers with the boxes as they are: its ARMO's BOD2 without the slots only its hidden ARMA have (a hooded robe with «Render headwear» off keeps the robe's and
    ''' gives back the hood's: the head is covered while what covers it is seen, user decision of 29-dec-2026). A slot no ARMA has goes with any of them. With every box on, the BOD2 as the engine reads
    ''' it. Nothing: none of its ARMA is in view.</summary>
    Private Function RanurasALaVista(equipMask As UInteger, addons As List(Of MainForm.MeshCandidate), conTodasLasCasillas As Boolean) As UInteger?
        Dim todas = 0UI, vistas = 0UI, alguna = False
        For Each c In addons
            todas = todas Or c.ArmaOwnSlotMask
            If Not CategoriaALaVista(NpcMeshCollector.ClassifyShapeCategory(c), conTodasLasCasillas) Then Continue For
            vistas = vistas Or c.ArmaOwnSlotMask : alguna = True
        Next
        If Not alguna Then Return Nothing
#If DEBUG Then
        ' EstadoAbGate --head-cover [hc-boxes]'s directed mutant: the whole garment while any part of it is seen
        If NpcGateMutant.Activo("prenda-entera") Then Return equipMask
#End If
        Return equipMask And (vistas Or Not todas)
    End Function

    ''' <summary>The box of what a worn item is (its display category) is on; <paramref name="conTodasLasCasillas"/>: every box is.</summary>
    Private Function CategoriaALaVista(cat As MainForm.ShapeRenderCategory, conTodasLasCasillas As Boolean) As Boolean
        If conTodasLasCasillas Then Return True
        Select Case cat
            Case MainForm.ShapeRenderCategory.ArmorOver : Return Toggles.RenderArmor
            Case MainForm.ShapeRenderCategory.Underarmor, MainForm.ShapeRenderCategory.GloveOutfit : Return Toggles.RenderUnderarmor
            Case MainForm.ShapeRenderCategory.Headwear : Return Toggles.RenderHeadwear
            Case MainForm.ShapeRenderCategory.BodySkin, MainForm.ShapeRenderCategory.NakedHands, MainForm.ShapeRenderCategory.HeadPart : Return Toggles.RenderBody
        End Select
        Return True
    End Function

    ''' <summary>The biped's attach list of what the boxes show; <paramref name="conTodasLasCasillas"/>: of all the actor has on, whatever the boxes say.</summary>
    Friend Function ConstruirAdjuntos(rd As MainForm.PreviewResolutionResult, Optional conTodasLasCasillas As Boolean = False) As AdjuntosDelRender
        ' --- Per-segment worn-slot occlusion, recomputed from the items CURRENTLY rendered ---
        ' Engine-faithful ORDER / other-items rule (resolver 0x14035E3B0, owner-slot branch 0x14035E54B),
        ' made toggle-aware: an item hidden by a render toggle (e.g. the Pipboy when "Render armor" is OFF)
        ' contributes NO slots, so the segments it was covering re-appear (a rolled-up sleeve drops back
        ' down). The occluder set is NOT the static load-time union — it is rebuilt here every apply.
        ' groupSlots[i] = the BOD2 of each worn garment (rd.WornGarments) with a box on: el self-exclude sale de la tabla de dueños. Un worn item aporta sólo
        ' while its render category is shown (same condition that drives RenderHide for that category).
        ' SLOT_PIPBOY (bit 30 = biped slot 60, Pipboy) now lives in the shared BipedSlots module.
        Dim groupSlots As New Dictionary(Of Integer, UInteger)
        ' SSE per-partición por-dueño (fase 1 de 0x14021DAE0): el engine mantiene, por biped-slot, el ARMA que
        ' GANÓ ese slot (owner en `entry+0x18` = puntero al ARMATURE). Aquí lo replicamos como un mapa slot→
        ' (model, priority) construido SÓLO desde los worn items ACTUALMENTE renderizados (toggle-aware). El
        ' `model` es el path del NIF del ítem (DictKey); en el attach el engine lo lee de vf+0x20 del bipedModel.
        ' En empate de slot gana el de mayor DNAM priority; a igualdad, el de después en el orden de iteración
        ' (engine tie=newer). Vacío/ignorado en FO4. Índice b (0..31) = biped slot 30+b (plegado 130..161→30..).
        ' Adjuntos al biped EN ORDEN DE ATTACH (piel primero, worn items después). La tabla de dueños y su
        ' regla de desempate NO se escriben acá: viven en NpcMeshCollector.TablaDeDuenosPorSlot, que es la
        ' sede única y la que ejerce el gate. Acá sólo se junta la entrada.
        Dim adjuntos As New List(Of NpcMeshCollector.AdjuntoDeBiped)
        ' ⛔ UN adjunto por CANDIDATO (= una ARMA de un ARMO adjuntado), no por SHAPE ni por ARMA. El writer
        ' corre una vez por cada ARMA de cada ARMO que se adjunta (FO4 0x1404629d0 → 0x14045f270 → writer;
        ' SSE 0x14027EAE0 → 0x14027CD90 → writer): una ARMA con N shapes es UNA pasada, pero la misma ARMA
        ' colgada de DOS ARMO son dos (las alas de DLC1EncDragon07, ARMO {45} y {46} con la ARMA {46}), y la
        ' PIEL repetida en el outfit también son dos: ningún camino vivo la saltea (FO4 0x1405235e0 no compara
        ' contra la piel —el salteo 0x1405063aa es código muerto—; SSE 0x1403C4080 / 0x1403C5484 tampoco).
        Dim armasAdjuntadas As New HashSet(Of Object)
        ' Por ARMA, los candidatos que la adjuntaron, EN ORDEN DE ATTACH. De acá sale cuál de ellos es el que
        ' se dibuja cuando el motor carga esa malla (ver EntradaQueCargaElModelo).
        Dim candidatosDeLaArma As New Dictionary(Of UInteger, List(Of (Armo As UInteger, Cand As MainForm.MeshCandidate)))
        ' Del CANDIDATO y no de sus formas: el writer adjunta la ARMA cuyo modelo cargó, aunque no traiga geometría (FO4 0x1403597E0 no mira el NIF), y ésa puede traer un art object.
        Dim Adjuntar As Action(Of MainForm.MeshCandidate) =
            Sub(c As MainForm.MeshCandidate)
                ' Sin ARMA resuelta, o sin slot propio, el ítem NO pasa por el writer (que es por ARMA): no puede ser dueño de ningún slot.
                Dim a = NpcMeshCollector.AdjuntoDe(c)
                If Not a.HasValue Then Exit Sub
#If DEBUG Then
                ' EstadoAbGate --art-objects [ao-owners]'s directed mutant: the table made from the shapes, without the models that have none
                If NpcGateMutant.Activo("ao-table-by-shapes") AndAlso c.ModelWithoutShapes Then Exit Sub
#End If
                Dim lista As List(Of (Armo As UInteger, Cand As MainForm.MeshCandidate)) = Nothing
                If Not candidatosDeLaArma.TryGetValue(c.ArmorAddonFormID, lista) Then
                    lista = New List(Of (Armo As UInteger, Cand As MainForm.MeshCandidate))
                    candidatosDeLaArma(c.ArmorAddonFormID) = lista
                End If
                If Not armasAdjuntadas.Add(NpcMeshCollector.IdentidadDeAdjunto(c, c.SourceFormID, c.ArmorAddonFormID)) Then Exit Sub
                lista.Add((c.SourceFormID, c))
                Dim adjunto = a.Value
                adjunto.Key = NameUtils.NormalizeDictionaryKeyWithMeshesPrefix(c.DictKey)          ' la de MeshDictKeys: la fase 1 las compara
                adjunto.WithoutGeometry = c.ModelWithoutShapes
                adjuntos.Add(adjunto)
            End Sub

        ' ⭐ PASE 0 — LA PIEL TAMBIÉN ES DUEÑA DE SLOTS.
        ' En el motor el ARMA de la piel se adjunta como cualquier otro y el writer del attach
        ' (0x140218AE0) le llena `entry+0x20` a cada slot que gana, así que la fase 1 (0x14021DAE0) ve un
        ' dueño ahí. Sin este pase, un slot que SÓLO posee la piel queda sin dueño y `CoveredForShape` no
        ' lo marca: la app dibuja particiones que el motor oculta. Medido: NakedTorso (00000D67) declara
        ' BOD2 0x174 = {32,34,35,36,38}; FineBoots01AA_UBE declara sólo el 37 y su NIF trae particiones
        ' {37,38} ⇒ el motor oculta la 38 (dueño MaleBody_1.NIF, otro model path) y sin esto se dibujaba
        ' encima de la pantorrilla del cuerpo.
        ' VA PRIMERO A PROPÓSITO: el desempate del attach (0x140218D5F, `ja` ⇒ gana el ocupante existente
        ' sólo si tiene MÁS prioridad) hace que a igual prioridad gane el que se adjunta DESPUÉS, y la
        ' prenda se adjunta después de la piel. Registrar la piel primero reproduce ese orden.
        ' ⛔ La piel NO entra en `groupSlots`/`occupiedVisible`: ése es el análogo de GetWornMask
        ' (0x14022B5A0), que recorre el INVENTARIO equipado, donde la piel no está.
        ' ⭐ Corre en LOS DOS JUEGOS. En Fallout 4 el writer 0x1403597E0 hace exactamente lo mismo: recorre
        ' los slots que el ARMA declara (0x1403599EA call [ARMA+0x30 vt+0x38]) y escribe el TESModel en
        ' table[slot]+0x30 (0x140359B23 mov [r12+8],rax, con r12 = &table[i]+0x28 por 0x140359898 +
        ' 0x140359B34), que es el puntero que el resolver compara con _stricmp en 0x14035E572/0x14035E58C.
        ' La piel no es un caso aparte para el writer, así que tampoco puede serlo acá.
        ' ⛔ SE ITERA LA LISTA RESUELTA, no `PreviewCtl.Model.meshes`. Los tres bucles de este método usaban
        ' la lista de la GPU y sólo para sacar `MeshData.Shape` —son los MISMOS objetos que
        ' `rd.Shapes`—, o sea que una ley que no depende del cuadro estaba acoplada al upload.
        ' Costaba tres cosas: (1) no se podía ejercer sin contexto GL, así que el gate canónico no la cubre;
        ' (2) fallaba EN SILENCIO — si el upload no ocurrió, o la lista todavía tenía las mallas del NPC
        ' anterior, cada shape se quedaba con su máscara vieja: medido, 35.047 líneas de un barrido salieron
        ' en vacío por exactamente esto—; (3) obligaba a subir geometría y texturas de cada NPC para leer
        ' números que no dependen de la GPU. Tampoco implementaba la lectura caritativa ("recorrer lo que se
        ' dibujó"): una shape ausente de `meshes` tampoco recibía máscara, se quedaba con la anterior.
        ' ⛔ POR KIND, no por la categoría de display. Con el filtro por categoría, una piel que no
        ' declare slot de cuerpo ni de manos cae en `Other` y no se registra nunca; y con la ley de
        ' "slot huérfano = CUBIERTO" eso deja a la criatura ENTERA cubierta. Medido con el barrido:
        ' `WinterholdJailFrostAtronach` salía con covered=0xFFFFFFFF y 1944/1944 triángulos ocultos.
        ' `SkinAtronachFrost` (0005B2E7) declara BOD2 = 0x1 = sólo el slot 30. Alcance del corpus:
        ' 22 de 224 razas de Skyrim y 5 de 109 de Fallout tienen la piel así.
        If conTodasLasCasillas OrElse Toggles.RenderBody Then
            For Each c In rd.AttachedCandidates.Where(Function(x) x.Kind = MainForm.MeshCandidateKind.Skin) : Adjuntar(c) : Next
        End If

        ' LA MÁSCARA WORN DEL MOTOR: el BOD2 de cada ARMO puesto, traiga lo que traiga su modelo -vacío, ausente o que no carga-: recorre el INVENTARIO antes de cargar ninguno
        ' (FO4 0x14051F530, desde 0x140506460; SSE 0x14022B5A0). La prenda cuenta mientras alguna de sus ARMA tenga su casilla encendida, y con lo que tapan las que se ven (RanurasALaVista).
        For i = 0 To rd.WornGarments.Count - 1
            Dim prenda = rd.WornGarments(i), aLaVista = RanurasALaVista(prenda.EquipMask, prenda.Addons, conTodasLasCasillas)
            If Not aLaVista.HasValue Then Continue For
#If DEBUG Then
            ' EstadoAbGate --art-objects [worn-mask]'s directed mutant: the garments counted by the shapes they brought
            If NpcGateMutant.Activo("worn-mask-by-shapes") AndAlso prenda.Addons.All(Function(c) c.ModelWithoutShapes) Then Continue For
#End If
            ' ⛔ ACÁ ESTABA EL STRIP DEL BIT DEL PIPBOY, y se fue con su heurística. El armador de la
            ' máscara worn del motor NO saca ningún bit: Fallout 4 0x14051F530 (0x14051F5A0 call [vt+0x238]
            ' / 0x14051F5A6 or [rbp],eax, salteando los formType 0x22/0x2B/0x2C) y Skyrim 0x14022B5A0.
            ' Strippear era inventar. El caso que el strip tapaba —el uniforme que declara el 60 de
            ' incidente ocultándole el antebrazo-60 a otra pieza— lo resuelve ahora la ley estructural del
            ' occluder (ver `occluderConDispositivo` más abajo), que es la del motor.
            ' ⭐ Y la máscara es el BOD2 del ARMO, CRUDO. El motor lee exactamente eso: FO4
            ' 0x14051F5A0 call [vt+0x238] = 0x140313B80, que hace 0x140313B89 call 0x1402FCB60
            ' (AsBipedObjectForm) + 0x140313B93 mov eax,[rax+8]; SSE el functor 0x1402422F0 hace
            ' 0x14024231D call 0x1401D21C0 + 0x140242327 mov ebx,[rax+8]. Los dos iteran el INVENTARIO
            ' equipado, no el 3D.
            ' ⛔ ACÁ ESTABA `own` = ShapeOwnSlots = ARMA ∪ (ARMO ∩ HEADWEAR_MASK), que es OTRA cantidad:
            ' sumaba bits que sólo declara la ARMA y tiraba bits del ARMO fuera de la región headwear.
            ' Medido: FO4 35 pares (ARMO, ARMA) con un bit de canal de cabeza SÓLO en la ARMA —los
            ' Clothes_RaiderMod_Hood, Armor_Power_Raider_Helm, los Hazmat— y 13 ARMO con un bit de
            ' cabeza que ninguna ARMA declara; SSE 132 y 210 (ArmorDragonPriestMask*: ARMA {30,31},
            ' ARMO {30,42}). Con esto el collect y el render usan LA MISMA cantidad de LAS MISMAS
            ' prendas; la única diferencia entre los dos sitios son las casillas, decisión de producto.
            groupSlots(i) = aLaVista.Value
        Next
        ' Los worn items van después de la piel y por eso ganan el empate. Corre en los DOS juegos: SSE 0x140218AE0 y FO4 0x1403597E0 escriben los dos el modelo por slot ganado.
        For Each c In rd.AttachedCandidates.Where(Function(x) x.Kind = MainForm.MeshCandidateKind.Outfit AndAlso CategoriaALaVista(NpcMeshCollector.ClassifyShapeCategory(x), conTodasLasCasillas))
            Adjuntar(c)
        Next
        Return New AdjuntosDelRender With {.GroupSlots = groupSlots, .Adjuntos = adjuntos, .CandidatosDeLaArma = candidatosDeLaArma}
    End Function

    ''' <summary>FO4 LooksMenu overlay layers per biped ENTRY, per skin shape (filled by
    ''' NpcMorphPoseResolver.ResolveOverlayLayers). F4EE runs once per biped entry i whose partClone holds the
    ''' model and keys the template by slotMaterial[i] (OverlayInterface.cpp:891-911, :425-454); the engine loads
    ''' an ARMA's model in ONE entry, the one EntradaQueCargaElModelo returns (0x14035a6d2..6de, 0x140358450).
    ''' So the layers a shape shows depend on the toggles too (they change who loads the model): they are
    ''' selected here, from the table, every time it is rebuilt.</summary>
    Friend ReadOnly OverlayCapasPorEntrada As New Dictionary(Of IRenderableShape, Dictionary(Of Integer, List(Of OverlayMaterialLayer)))

    Friend Sub AplicarSlotDeOverlays(rd As MainForm.PreviewResolutionResult, tabla As NpcMeshCollector.DuenosDeSlot)
        SyncLock OverlayCapasPorEntrada
            For Each kv In OverlayCapasPorEntrada
                Dim armaId As UInteger = 0UI
                rd.ShapeArmaAddonFormID.TryGetValue(kv.Key, armaId)
                Dim b = If(armaId = 0UI, -1, NpcMeshCollector.EntradaQueCargaElModelo(tabla, armaId))
                Dim capas As List(Of OverlayMaterialLayer) = Nothing
                ' b is a biped entry 0..31; F4EE's loop is i = 0..30 (OverlayInterface.cpp:897).
                If b < 0 OrElse b > 30 OrElse Not kv.Value.TryGetValue(b, capas) Then capas = Nothing
                kv.Key.OverlayLayers = capas
            Next
        End SyncLock
    End Sub

    ''' <summary>Why <see cref="ApplyRenderToggleVisibility"/> hid each shape it hid (RenderHide), its reasons in its order; written there, read
    ''' by the gates (CierreEnLoteNpcGate export-scene: the shapes the view does not draw, by reason). Debug only, and of the shapes on screen only:
    ''' emptied at each pass, or it would keep every visited NPC's hidden shapes with their NIFs (N1 of 23-dec-2026).</summary>
#If DEBUG Then
    Friend ReadOnly MotivoDeOcultar As New Dictionary(Of IRenderableShape, String)(ReferenceEqualityComparer.Instance)
#End If

    ''' <summary>One reason of the shape being hidden, for <see cref="MotivoDeOcultar"/>: in Release neither the call nor its text exists.</summary>
    <Conditional("DEBUG")>
    Private Shared Sub AnotarMotivo(ByRef motivos As String, motivo As String)
        motivos = If(motivos Is Nothing, motivo, motivos & "; " & motivo)
    End Sub

    Public Sub ApplyRenderToggleVisibility()
        ' El guard dice lo que el método NECESITA. Ya no toca el control ni el modelo: sólo lee
        ' LastRenderData y escribe las máscaras de sus shapes. Exigir un Model cargado hacía que la ley
        ' no corriera —en silencio— hasta que hubiera upload.
#If DEBUG Then
        MotivoDeOcultar.Clear()
#End If
        If LastRenderData Is Nothing OrElse LastRenderData.Shapes Is Nothing Then Return
        Dim renderArmor = Toggles.RenderArmor
        Dim renderUnderarmor = Toggles.RenderUnderarmor
        Dim renderBody = Toggles.RenderBody
        Dim renderHeadwear = Toggles.RenderHeadwear
        Dim renderGore = Toggles.RenderGore
        ' La ley per-partición/per-segmento y la de "¿se carga la malla?" son las mismas en los dos juegos;
        ' esto sólo elige la máscara de head parts (canal de pelo SSE vs canales A/B/C de FO4).
        Dim isSse As Boolean = (Config_App.Current.Game = Config_App.Game_Enum.Skyrim)

        Dim adj = ConstruirAdjuntos(LastRenderData)
        Dim groupSlots = adj.GroupSlots
        Dim adjuntos = adj.Adjuntos
        Dim candidatosDeLaArma = adj.CandidatosDeLaArma
        Dim occupiedVisible As UInteger = 0UI
        For Each kv In groupSlots : occupiedVisible = occupiedVisible Or kv.Value : Next

        ' SSE head-part occlusion (engine attach 0x14021DAE0 fase 2): la máscara per-partición de head-parts
        ' NO es occupiedVisible ∩ HeadOcclusionMask sino el BOD2 COMPLETO del ítem que ocupa el slot de pelo
        ' (30+B). Se recomputa desde los grupos ACTUALMENTE renderizados (respeta los toggles) con la MISMA
        ' regla que SelectWinningCandidates → NpcMeshCollector.HeadPartHideMask (un único sitio con la regla).
        ' Vacío en FO4, pero ⛔ NO porque Fallout 4 carezca de fase 2 —la tiene, y es la misma ley— sino
        ' porque su driver de head parts es OTRA cosa y va por canal (HeadPartChannelMask: aplica A, B y C
        ' a tipos de head-part distintos), mientras que la fase 2 aplica UNA máscara a todo el subárbol.
        ' La fase 2 de FO4 vive en el post-loop del resolver de CUERPO 0x14035E3B0: entra sólo si el slot de
        ' attach es el canal B o C de la raza (0x14035E6EF / 0x14035E6F8), recorre los 32 slots
        ' (0x14035E710 … 0x14035E7DE inc r12d / 0x14035E7E5 cmp r12d,0x20 / jl), agrupa por el ARMA guardado
        ' en element+0x28 (0x14035E725, escrito por 0x140359B17) y por cada OTRO slot que ese mismo ARMA
        ' ganó llama al walker 0x140360540 sobre el nodo de cara (Actor::vf+0x408 = 0x140C8D520), que oculta
        ' —sólo HIDE, nunca SHOW— el sub-segmento tagueado 30+i.
        ' ⛔ ESTA NOTA DECÍA QUE ERA INERTE Y ERA FALSO. Decía "el pelo trae {30,31}, así que lo único que
        ' puede ocultar es el 31", suponiendo que el walker corre sobre la pieza de pelo. Corre sobre el
        ' NODO DE CARA ENTERO (0x14035E762 call [vt+0x408] = 0x140C8D520, y 0x140360540 recorre el subárbol),
        ' así que alcanza a ojos, boca, nuca, cara y barba. Medido sobre el corpus: 2135 mallas de head part
        ' traen tag 32 —2043 son ojos de tipo 2—, 21 traen el 48 y 178/169 traen 30/31; y 33 ARMO vanilla
        ' cuyo ARMA gana el canal de pelo declaran el slot 32 que su ARMO NO declara (22 el slot 50), que es
        ' exactamente lo único que la fase 2 puede aportar por encima del worn mask.
        ' ⇒ NO es inerte, y está cableada abajo (fase2FO4). La ley es: para el slot que ES el canal de
        ' pelo (0x14035E6EF cmp [raza+0x1b4],r13d) o el de barba (0x14035E6F8 cmp [raza+0x1b8],r13d), se
        ' toma el ARMA que ganó ese slot (0x14035E720 mov rax,[rcx+rdi+0x28]), se juntan los OTROS slots
        ' que ESA MISMA ARMA ganó (0x14035E725 cmp [rbp],rax, loop de 32 en 0x14035E7DE/0x14035E7E5) y se
        ' zapea el sub-segmento tagueado 30+i (0x1403605A0 lea r8d,[rbp+0x1e] → 0x1416C3860 → 0x1416C34B0).
        ' ⛔ El destino es el NODO DE CARA ENTERO —0x14035E762 call [vt+0x408] = 0x140C8D520, que resuelve
        ' "BSFaceGenNiNodeSkinned", y 0x140360540 recorre el subárbol por [vt+0x20]/[+0x128]— así que NO va
        ' por tipo de head part: alcanza a ojos, boca, cara, nuca y barba igual que al pelo. Y son DOS
        ' disparadores, no uno: B y C.
        ' ⛔ Sólo HIDE: 0x1416C34B0 hace add byte [rec+0x10],1 y con 0xFF sigue al próximo segmento; no hay
        ' fallback a SetAppCulled, así que la fase 2 nunca oculta un nodo entero.

        ' SSE oclusión per-partición por-dueño (fase 1 de 0x14021DAE0): la máscara de slots CUBIERTOS de una
        ' malla = todos los slots cuyo dueño es un ítem con OTRO NIF. Una partición se oculta ⟺ su slot lo
        ' posee un ítem cuyo model path (DictKey) difiere del de esta malla. El engine compara con `_stricmp`
        ' (case-insensitive, import de api-ms-win-crt-string) el model del owner(slot) contra el model M de la
        ' malla. Self-exclude natural: los slots que la propia malla posee tienen su MISMO DictKey ⇒ no entran.
        ' La puerta de RAZA de la fase 1 (la partición se oculta si su slot NO está en el BOD2 de la RACE: `race+0x60`, IsSlotOccupied
        ' 0x1401D2170, llamada desde 0x14021DBE5) corre sólo con el 5.º argumento de 0x14021DAE0 en 1, y ese bool vale 1 SÓLO si el actor
        ' es el JUGADOR ([0x143230778]) y 0x140748CF0 devuelve verdadero, por los dos caminos al despachador: ProcessAttachments
        ' (0x140218F44..F60; si no, 0 en 0x140218F84..F87) y QueuedCharacter -> 0x14021BFA0 (`dil = 0` en 0x14021C04A; 1 sólo en
        ' 0x14021C04D..06A); el otro llamador de 0x14021DAE0, 0x14021DA00, recibe el mismo r9b desde 0x140218E50 (0x14021903A)
        ' (s5\s5_re.md 3.2, verificado: s5\verif\veredicto_verif.md §3). NPC Manager dibuja NPC, nunca al jugador: la puerta no corre, y
        ' no transcribirla en el camino de dibujo es la ley (S5 F4.3). Fallout 4 tiene su propio término de raza en el resolver
        ' 0x14035E3B0: ver BSTriShapeGeometry.SegmentoOculto.
        Dim tablaDeSlots = NpcMeshCollector.TablaDeDuenosPorSlot(adjuntos, Config_App.Current.Game)
        AplicarSlotDeOverlays(LastRenderData, tablaDeSlots)
        Dim recortadas = DecidirLaCabeza(LastRenderData, occupiedVisible, tablaDeSlots)
        ' ⭐ QUÉ SE DIBUJA ENTERO, en LOS DOS JUEGOS: la malla de una ARMA sólo existe si una entrada de la
        ' tabla la carga (NpcMeshCollector.EntradaQueCargaElModelo, con sus VA). Si varios candidatos
        ' comparten esa ARMA, el motor carga UNA malla, y la entrada queda con lo que escribió el ÚLTIMO
        ' attach: una misma ARMA siempre gana el loop 2 contra sí misma (FO4 0x140359a6a cmp rcx,r13 / je;
        ' SSE 0x140218D71 cmp rcx,rbp / je) y reescribe parent e instancia. ⇒ el candidato dibujado es el
        ' ÚLTIMO adjuntado cuyo ARMO es el de la entrada; con la piel repetida en el outfit, la copia del
        ' outfit (FO4: la entrada queda con {ARMO, instancia del ítem}). Sin candidato de ese ARMO —la
        ' estampa SSE de un ARMO ajeno, 0x140218DEE— la malla es la del dueño: su último attach.
        ' ⛔ ACÁ NO HAY `IsCoveredByOutfit`. Esa era una ley inventada —cruce de la SlotMask de la piel
        ' (ARMA ∪ ARMO ∩ cabeza) con la unión de las prendas, sin VA— que ocultaba al Mirelurk entero bajo
        ' un percebe {32} porque su ARMO de piel declara {30..33}, y que dejaba las NakedHands dibujadas
        ' bajo un ARMO que declara 34/35 (el motor las desaloja por el loop 1).
        Dim candidatoDibujado = CandidatoDibujadoDe(candidatosDeLaArma, tablaDeSlots)
        ' An art object with only particles has no shape below: its NIF knows whether the actor has it (the notice of its particles reads it)
        For Each kv In LastRenderData.CandidateNif.Where(Function(x) x.Key.Kind = MainForm.MeshCandidateKind.ArtObject)
            kv.Value.ActorEffectHung = EfectoColgado(kv.Key, candidatoDibujado) AndAlso (kv.Key.EffectOwners IsNot Nothing OrElse Toggles.RenderEffects)
        Next
        EscribirElShaderDelActor(LastRenderData)
        Dim CoveredForShape As Func(Of String, UInteger) =
            Function(shapeKey As String) NpcMeshCollector.SlotsCubiertosPorOtroModelo(tablaDeSlots, shapeKey)
        ' Estado del slot occluder para ESTE actor: uno solo, derivado de la tabla de dueños y del BOD2 del
        ' ARMO de cada adjunto. Ver NpcMeshCollector.OccluderConDispositivo — reemplaza la identidad por
        ' default object (ShapeIsPipboyDevice) Y el strip del bit, que no son la ley del motor.
        Dim occluderConDispositivo As Boolean =
            NpcMeshCollector.OccluderConDispositivo(tablaDeSlots, LastRenderData.PipboySlotMask)

        ' Fase 2 del attach. VA ACÁ y no antes porque necesita la TABLA DE DUEÑOS: el motor pregunta por
        ' el ARMA que GANÓ el slot de pelo y por los otros slots que ESA ganó (0x14021DD4D/0x14021DD52),
        ' no por los BOD2 declarados de las ARMA que lo intersectan. El canal de pelo de SSE es un solo
        ' bit, así que HeadHairSlotMask sirve tal cual (allá RaceHairSecondBit devuelve 0).
        Dim sseHeadMask As UInteger = If(isSse,
            NpcMeshCollector.HeadPartHideMask(LastRenderData.HeadHairSlotMask, occupiedVisible, tablaDeSlots), 0UI)

        ' ⛔ POR QUÉ "Render headwear" OFF NO le saca la gorra al escudero, y por qué NO se arregla acá.
        ' `ClothesSquire` (BOD2 {30,33,34,35}) cubre cabeza y cuerpo en UNA sola malla, así que no cae en
        ' la categoría `Headwear` y ocultarlo entero escondería el traje. La idea era zapear por segmento
        ' su rebanada de cabeza — y NO SE PUEDE: medido, `Clothes\Squire\Squire.nif` no trae NINGÚN tag
        ' de segmento (sus dos shapes dan el set vacío), o sea que gorra y cuerpo son la misma geometría
        ' indiferenciada y no hay nada que seleccionar.
        ' Y el zap tampoco servía para el resto: de los 46 ARMO de Fallout que cubren cabeza Y cuerpo,
        ' sólo 4 mallas traen un tag de la región de cabeza (MHat, MHelmet, MHelmetDamaged,
        ' GrandmaMonkHat) y esas cuatro son mallas SEPARADAS cuyo candidato toma el slot del ARMA, así que
        ' ya salen como `Headwear` y el toggle ya las alcanza. Cero casos ganados ⇒ era código muerto.
        ' Alcance de lo que queda sin resolver: 8 NPC en Fallout (escuderos) y 3 en Skyrim, dos de los
        ' cuales son un fantasma y el jinete sin cabeza.
        Dim fase2FO4 As UInteger = 0UI
        If Not isSse Then
            fase2FO4 = NpcMeshCollector.SlotsDeFase2(tablaDeSlots, LastRenderData.HeadHairFirstBit) Or
                       NpcMeshCollector.SlotsDeFase2(tablaDeSlots, LastRenderData.HeadFacialHairMask)
        End If

        ' [OCCL-DEBUG] gated by Logger.Enabled (zero cost when off; app-only diagnostic, B.1-compliant).
        ' Dumps the per-actor occlusion inputs so a visual occlusion bug can be read from the log:
        ' the rendered worn-slot union + each worn-item group's own-slot mask.
        If Logger.Enabled Then
            Dim grpSb As New System.Text.StringBuilder()
            For Each kv In groupSlots : grpSb.Append($"g{kv.Key}=0x{kv.Value:X} ") : Next
            Dim ovDbg = occupiedVisible
            Dim grpDbg = grpSb.ToString().TrimEnd()
            Dim hmDbg = sseHeadMask
            Dim rhDbg = renderHeadwear : Dim raDbg = renderArmor : Dim ruDbg = renderUnderarmor : Dim rbDbg = renderBody : Dim rgDbg = renderGore
            ' SSE: dump del mapa de dueños por-slot (fase 1 de 0x14021DAE0). owner(slot).model = DictKey del ARMA
            ' que ganó ese slot; sólo el basename para compactar. Vacío en FO4 (arrays sin poblar).
            Dim ownSb As New System.Text.StringBuilder()
            If isSse Then
                For b As Integer = 0 To 31
                    If tablaDeSlots.Dueno(b) IsNot Nothing Then ownSb.Append($"{30 + b}→{System.IO.Path.GetFileName(tablaDeSlots.Dueno(b))} ")
                Next
            End If
            Dim ownDbg = ownSb.ToString().TrimEnd()
            Logger.LogLazy(Function() $"[OCCL] apply: headwear={rhDbg} armor={raDbg} underarmor={ruDbg} body={rbDbg} gore={rgDbg} occupiedVisible=0x{ovDbg:X} headMask=0x{hmDbg:X} groups=[{grpDbg}] owners=[{ownDbg}]")
        End If

        Dim hidden As Integer = 0
        Dim shown As Integer = 0
        Dim ensamblajeCambio As Boolean = False
        For Each shape In LastRenderData.Shapes
            If shape Is Nothing Then Continue For
            Dim cat As MainForm.ShapeRenderCategory = MainForm.ShapeRenderCategory.Other
            LastRenderData.ShapeCategory.TryGetValue(shape, cat)
            ' Push the per-segment occlusion mask the render index filter (EnsureZapIndexBuffer) consumes.
            ' Head parts, by the garments in view, whatever their box (user decision of 29-dec-2026):
            '   • SSE: engine attach 0x14021DAE0 fase 2 — el BOD2 COMPLETO del ítem que ocupa el slot de pelo
            '     (30+B), recomputado por render desde los grupos renderizados (sseHeadMask =
            '     NpcMeshCollector.HeadPartHideMask). NO occupiedVisible ∩ HeadOcclusionMask (eso daba sólo el
            '     bit del slot de pelo, dejando visibles las demás particiones del casco).
            '   • FO4: la rebanada del worn set renderizado que corresponde AL CANAL DE ESTE HEAD-PART
            '     (NpcMeshCollector.HeadPartChannelMask), no la unión plana de A|B|B+1|C. El driver
            '     0x140506460 recorre los canales por separado y se los aplica a TIPOS distintos: B/B+1 al
            '     head-part tipo 3 y C al tipo 4. Un tipo sin canal (ojos, cejas, nuca) recibe 0 — a esos
            '     sólo los alcanza la cascada del face-cull A, que es whole-node y la resuelve
            '     SelectWinningCandidates, no esta máscara per-segmento.
            ' Worn items y piel: la máscara de slots que NO ocupa el propio modelo, de la tabla de dueños
            ' (CoveredForShape). ⛔ Ya NO es "el OR de los otros grupos": esa rama era identidad de GRUPO y
            ' no sabía de slots vacíos. El slot 60 compartido lo resuelve ahora `occluderConDispositivo`.
            ' Estado del slot occluder: uno solo por actor, así que va igual en toda shape. Los head parts
            ' no tienen rama occluder (OccluderSlotMask = 0 abajo), así que ahí el valor no se lee.
            shape.OccluderConDispositivo = occluderConDispositivo
            ' Camino del motor de ESTA shape (fija el default de una partición fuera de banda) y slot
            ' occluder de la raza. Head parts: camino de head-part y SIN occluder — el driver de head-parts
            ' (0x140506460 / 0x1403C2940) no tiene rama de swap N+100 ni de occluder-order.
            shape.OcclusionAsWornItem = (cat <> MainForm.ShapeRenderCategory.HeadPart)
            shape.OccluderSlotMask = If(cat = MainForm.ShapeRenderCategory.HeadPart, 0UI, LastRenderData.PipboySlotMask)
            If cat = MainForm.ShapeRenderCategory.HeadPart Then
                If isSse Then
                    ' SSE fase 2: NO es por tipo. El walker 0x14021DF20 recorre TODO el subárbol de la
                    ' cabeza aplicando la misma máscara, así que acá va la del ítem del slot de pelo.
                    shape.CoveredSlotsMask = sseHeadMask
                Else
                    Dim hpType As Integer = -1
                    LastRenderData.ShapeHeadPartType.TryGetValue(shape, hpType)
                    Dim canal As UInteger = NpcMeshCollector.HeadPartChannelMask(
                        hpType, LastRenderData.HeadHairSlotMask, LastRenderData.HeadFacialHairMask)
                    ' (worn ∩ canal DEL TIPO) ∪ fase 2. El primer término es por tipo porque el driver
                    ' recorre los canales por separado y se los aplica a tipos distintos (B/B+1 al tipo 3
                    ' en 0x1405066B5, C al tipo 4); el segundo NO, porque el walker de la fase 2 corre
                    ' sobre el nodo de cara entero y no mira el tipo de nada.
                    shape.CoveredSlotsMask = (occupiedVisible And canal) Or fase2FO4
                End If
            Else
                ' Oclusión per-slot por DUEÑO, en LOS DOS JUEGOS. Toda malla no-headpart (piel desnuda Y
                ' outfits) recibe la máscara de slots que NO ocupa su propio modelo. La ley es la misma en
                ' los dos motores: visible ⟺ el slot lo ocupa un ítem con MI mismo model path
                ' (FO4 0x14035E595 _stricmp + 0x14035E5A6 cmove edi,eax; SSE 0x1417C91E8 + 0x14021DC50), y
                ' se oculta tanto si lo ocupa otro como si NO LO OCUPA NADIE (FO4 0x14035E563 cmp
                ' [rcx+r8+0x30],r12 + je; SSE 0x14021DC09). El self-exclude sale gratis: los slots que la
                ' propia malla ganó tienen su MISMO DictKey.
                ' ⛔ ACÁ ESTABA la rama de FO4 con `others` (unión de los OTROS grupos de groupSlots). Era
                ' identidad de GRUPO en vez de identidad de MODEL PATH, y además no sabía de slots vacíos —
                ' o sea la segunda causa de HIDE del motor no existía. Con esto hay UNA sola sede
                ' (TablaDeDuenosPorSlot + SlotsCubiertosPorOtroModelo) para los dos juegos.
                ' ⛔ Los ATTACHMENTS no entran acá. Montan por SOCKET, no por biped slot: no están en la
                ' tabla de bipeds, y el resolver per-slot del motor recorre LA TABLA (FO4 0x14035E3B0 /
                ' SSE 0x14021DAE0), no el árbol 3D. Sin este corte, `CoveredForShape` les devuelve
                ' 0xFFFFFFFF —no son dueños de nada— y con "huérfano = CUBIERTO" se les zapea cada
                ' segmento tagueado. Medido con el barrido: `Percy` (HandyRace) perdía
                ' `LegsHandyThruster1AR1A` entero (396/396), `HandyRearArmor` 300/452 y `TorsoHandy` 334/4698.
                Dim kindSh As MainForm.MeshCandidateKind = MainForm.MeshCandidateKind.Outfit
                LastRenderData.ShapeKind.TryGetValue(shape, kindSh)
                If Not NpcMeshCollector.EsAdjuntoDeBiped(kindSh) Then
                    shape.CoveredSlotsMask = 0UI
                Else
                    Dim shapeKey As String = Nothing
                    LastRenderData.MeshDictKeys.TryGetValue(shape, shapeKey)
                    shape.CoveredSlotsMask = CoveredForShape(shapeKey)
                End If
            End If
            ' ¿El motor carga la malla de ESTE candidato? Lo que un toggle apaga no se adjuntó, así que tampoco figura acá. True para lo que no pasa por la tabla ni cuelga de lo que pasa.
            Dim modeloCargado = ModeloCargadoDe(LastRenderData, shape, candidatoDibujado)
            ' The toggles change which entry loads a model (EscribirEnsamblajeDe, the one writer): a change marks the buckets dirty below.
            ensamblajeCambio = EscribirEnsamblajeDe(LastRenderData, shape, tablaDeSlots, modeloCargado) OrElse ensamblajeCambio
            Dim occludedByHeadwear As Boolean = False
            LastRenderData.ShapeOccludedByHeadwear.TryGetValue(shape, occludedByHeadwear)
            Dim meatcapCls As MainForm.MeatcapClassification = MainForm.MeatcapClassification.Normal
            LastRenderData.ShapeMeatcap.TryGetValue(shape, meatcapCls)

            Dim hide As Boolean = False
            Dim motivos As String = Nothing
            ' Render gore OFF → ocultar meatcap shapes (BSSubIndexTriShape sub-segments con
            ' userSlotID en SECTIONCAP/TORSOCAP del enum NIF o en el rango Gore 100/102/103 del
            ' .xrc de BS-OS). Geometría interna del corte que sólo se ve post-dismemberment. ON
            ' las muestra para inspección.
            If Not renderGore AndAlso meatcapCls <> MainForm.MeatcapClassification.Normal Then hide = True : AnotarMotivo(motivos, $"Render gore off: a meatcap ({meatcapCls})")
            ' Render armor OFF → hide piezas [A] over-armor.
            If Not renderArmor AndAlso cat = MainForm.ShapeRenderCategory.ArmorOver Then hide = True : AnotarMotivo(motivos, "Render armor off: an over-armor piece")
            ' Render underarmor OFF → hide ropa que cubre body/hands desnudos: Underarmor (Outfit
            ' con BODY/[U]) + GloveOutfit (Outfit con hand bits). Apagar estos destapa el Skin
            ' subyacente, replicando el efecto in-game `unequipall`.
            If Not renderUnderarmor AndAlso (cat = MainForm.ShapeRenderCategory.Underarmor OrElse cat = MainForm.ShapeRenderCategory.GloveOutfit) Then hide = True : AnotarMotivo(motivos, "Render underarmor off")
            ' Render body OFF → hide cuerpo desnudo del NPC: body skin + naked hands + head parts.
            ' Aplica independientemente de si el motor carga o no la malla de la piel.
            If Not renderBody AndAlso (cat = MainForm.ShapeRenderCategory.BodySkin OrElse cat = MainForm.ShapeRenderCategory.NakedHands OrElse cat = MainForm.ShapeRenderCategory.HeadPart) Then hide = True : AnotarMotivo(motivos, "Render body off")
            ' Render headwear OFF → hide cualquier headwear (Outfit con bits cabeza/cara puros).
            If Not renderHeadwear AndAlso cat = MainForm.ShapeRenderCategory.Headwear Then hide = True : AnotarMotivo(motivos, "Render headwear off")
            ' Piel o worn item cuya malla el motor NO carga (desalojada, pisada, o sin slot compartido con su
            ' ARMO): no se dibuja, en los DOS juegos y sin mirar la categoría. Ver EntradaQueCargaElModelo.
            ' Los toggles siguen mandando por construcción: una prenda apagada no se adjunta, así que no le
            ' saca la entrada a la piel y la piel reaparece (el efecto `unequipall`).
            If Not modeloCargado Then hide = True : AnotarMotivo(motivos, "the engine loads no model for this biped entry (EntradaQueCargaElModelo: the slot is won by another item's model, or no slot is shared with its ARMO), or for any ARMA that names this art object")
            ' "Render effects" off: what the actor's permanent abilities hang from it (their shader: EscribirElShaderDelActor)
            If Not Toggles.RenderEffects AndAlso EsDeUnaHabilidad(LastRenderData, shape) Then hide = True : AnotarMotivo(motivos, "Render effects off: an ability's art object")
            ' HeadPart que tapa una prenda a la vista → hide (pelo bajo casco, etc). Vuelve cuando ninguna de las que se ven lo tapa.
            If occludedByHeadwear AndAlso cat = MainForm.ShapeRenderCategory.HeadPart Then hide = True : AnotarMotivo(motivos, "a head part the worn headwear occludes (the vanilla occlusion of hair under a hat)")

            shape.RenderHide = hide
#If DEBUG Then
            If hide Then MotivoDeOcultar(shape) = motivos
#End If
            If hide Then hidden += 1 Else shown += 1

            ' [OCCL-DEBUG] per-shape occlusion decision (gated; computes the predicted hidden-triangle
            ' count via the SAME ComputeHiddenTriangles the renderer applies, so the log mirrors what the
            ' viewport will do). Lets a visual occlusion error be read from fo4lib.log shape-by-shape.
            If Logger.Enabled Then
                Dim cmDbg = shape.CoveredSlotsMask
                Dim ownDbg As UInteger = 0UI : LastRenderData.ShapeOwnSlots.TryGetValue(shape, ownDbg)
                Dim siDbg = TryCast(shape.NifShape, NiflySharp.Blocks.BSSubIndexTriShape)
                Dim bipedDbg As String = "-"
                Dim hidDbg As Integer = 0, totDbg As Integer = 0
                If siDbg IsNot Nothing Then
                    ' FO4: segmented BSSubIndexTriShape.
                    bipedDbg = String.Join(",", BSTriShapeGeometry.GetBipedObjects(siDbg))
                    Dim occlDbg = BSTriShapeGeometry.ComputeHiddenTriangles(siDbg, cmDbg, shape.OccluderSlotMask, shape.OccluderConDispositivo)
                    totDbg = occlDbg.Length
                    For Each h In occlDbg
                        If h Then hidDbg += 1
                    Next
                ElseIf isSse AndAlso shape.NifContent IsNot Nothing AndAlso shape.NifShape IsNot Nothing Then
                    ' SSE: mirror the REAL render path (BSDismember partitions) so the log tells the truth.
                    ' The old code only cast to BSSubIndexTriShape (an FO4 type) → SSE shapes always logged
                    ' biped={-} hiddenTris=0/0 even when occlusion ran. This computes the actual SSE result.
                    Dim bps = shape.NifContent.GetTriangleBodyParts(shape.NifShape)
                    If bps IsNot Nothing AndAlso bps.Count > 0 Then
                        bipedDbg = String.Join(",", bps.Where(Function(v) v >= 0).Distinct().OrderBy(Function(v) v))
                        Dim occlDbg = shape.NifContent.ComputeHiddenTrianglesDismember(shape.NifShape, cmDbg, shape.OcclusionAsWornItem)
                        If occlDbg IsNot Nothing Then
                            totDbg = occlDbg.Length
                            For Each h In occlDbg
                                If h Then hidDbg += 1
                            Next
                        End If
                    Else
                        bipedDbg = "no-dismember-parts"
                    End If
                End If
                Dim nmDbg = If(shape.ShapeName, "?"), catDbg = cat, hideDbg = hide, cargadoDbg = modeloCargado
                Logger.LogLazy(Function() $"[OCCL]   shape='{nmDbg}' cat={catDbg} own=0x{ownDbg:X} coveredMask=0x{cmDbg:X} hiddenTris={hidDbg}/{totDbg} biped={{{bipedDbg}}} cargado={cargadoDbg} renderHide={hideDbg}")
            End If
        Next
        ' Tacos altos: el piso baja la MAYOR altura entre las mallas que SE DIBUJAN (sólo lectura; la ley de cada
        ' juego vive en HighHeels.ForInstalledMesh). Va acá porque este es el único lugar que decide qué se
        ' dibuja: apagar "Render armor" saca las botas y el piso vuelve a su lugar.
        Dim alturaPorMalla As New Dictionary(Of String, Double)(StringComparer.OrdinalIgnoreCase)
        Dim tacos As Double = 0
        For Each shape In LastRenderData.Shapes
            If shape Is Nothing OrElse shape.RenderHide Then Continue For
            Dim meshKey As String = Nothing
            LastRenderData.MeshDictKeys.TryGetValue(shape, meshKey)
            Dim h As Double
            If meshKey Is Nothing OrElse Not alturaPorMalla.TryGetValue(meshKey, h) Then
                h = HighHeels.ForInstalledMesh(meshKey, shape.NifContent)
                If meshKey IsNot Nothing Then alturaPorMalla(meshKey) = h
            End If
            tacos = Math.Max(tacos, h)
        Next
        If PreviewCtl IsNot Nothing Then
            PreviewCtl.Intent.FloorOffset = -tacos
            If PreviewCtl.Model IsNot Nothing Then PreviewCtl.Model.FloorOffset = -tacos
        End If
        ' RefreshRender fuerza repaint inmediato del control GL (Invalidate). InvalidateRender
        ' va por el pipeline que requiere DirtyFlags y aquí no hay nada dirty — sólo flip de
        ' RenderHide en shapes existentes que el shader respeta en cada frame.
        ' ⛔ El ÚNICO uso del control que queda, y es un EFECTO, no la ley: pedir el redibujado. Va
        ' condicionado porque el guard de arriba ya no exige control —el método calcula máscaras sobre
        ' `LastRenderData` y eso no necesita nada del render—. Sin este `IsNot Nothing` quedaba un
        ' NullReferenceException latente para todo llamador sin PreviewCtl.
        ' S5 F2.1: an ActorAssembly that changed changes the registration, which the model computes when it rebuilds its buckets.
        If ensamblajeCambio AndAlso PreviewCtl IsNot Nothing AndAlso PreviewCtl.Model IsNot Nothing Then PreviewCtl.Model.MarkRenderBucketsDirty()
        ' the hair's cut travels in the morph plan (HairTopZapResolver): the ones that changed go through it again
        If recortadas.Count > 0 AndAlso PreviewCtl IsNot Nothing Then
            PreviewCtl.Intent.MarkDirty(RenderDirtyFlags.Morphs, recortadas)
            PreviewCtl.InvalidateRender()
        End If
        If PreviewCtl IsNot Nothing Then PreviewCtl.RefreshRender()
    End Sub

    ''' <summary>WHAT THE GARMENTS IN VIEW HIDE OF THE HEAD, both games, the one place that decides it: NpcMeshCollector.TapadoPorLoPuesto for every shape of a head part, into
    ''' <paramref name="rd"/>.ShapeOccludedByHeadwear and ShapeZapHairParts (and the shape's ApplyZaps, which makes the cut seen). <paramref name="worn"/> and <paramref name="tabla"/>: the garments the boxes show
    ''' (<see cref="ConstruirAdjuntos"/>). Returns the shapes whose cut changed.</summary>
    Private Function DecidirLaCabeza(rd As MainForm.PreviewResolutionResult, worn As UInteger, tabla As NpcMeshCollector.DuenosDeSlot) As List(Of IRenderableShape)
        Dim cambiaron As New List(Of IRenderableShape)
        For Each kv In rd.ShapeCandidate.Where(Function(x) x.Value.Kind = MainForm.MeshCandidateKind.HeadPart).ToList()
            Dim d = NpcMeshCollector.TapadoPorLoPuesto(kv.Value, rd, worn, tabla)
#If DEBUG Then
            ' EstadoAbGate --head-cover [hc-boxes]'s directed mutant: «Render headwear» off uncovers the head whatever is seen over it (the rule before)
            If NpcGateMutant.Activo("cabeza-por-la-casilla") AndAlso Not Toggles.RenderHeadwear Then d = (False, HairZapParts.None)
#End If
            Dim antes As HairZapParts = HairZapParts.None
            rd.ShapeZapHairParts.TryGetValue(kv.Key, antes)
            If antes <> d.Recorte Then cambiaron.Add(kv.Key)
            rd.ShapeOccludedByHeadwear(kv.Key) = d.Oculta
            rd.ShapeZapHairParts(kv.Key) = d.Recorte
            kv.Key.ApplyZaps = d.Recorte <> HairZapParts.None
        Next
        Return cambiaron
    End Function

    ''' <summary>The same, before the first draw (NpcMorphPoseResolver.BuildHairTopZapResolver): the boxes as they are now, over a render whose shapes were just loaded.</summary>
    Friend Sub DecidirLaCabeza(rd As MainForm.PreviewResolutionResult)
        Dim adj = ConstruirAdjuntos(rd)
        DecidirLaCabeza(rd, adj.GroupSlots.Values.Aggregate(0UI, Function(acc, x) acc Or x), NpcMeshCollector.TablaDeDuenosPorSlot(adj.Adjuntos, Config_App.Current.Game))
    End Sub

    ''' <summary>S5 F7i: the shapes' ActorAssembly of <paramref name="rd"/> BEFORE any worn law reads it (MainForm.BuildRenderPlan, as soon as
    ''' the shapes exist). The plan's own reader is the whole models' mount (NpcMountingResolver.ApplyWholeMount -&gt; GameAttachLaw.MountWhole:
    ''' written after the plan, every shape was still Loose there and no whole model was ever hung - a shield stayed at the actor's origin;
    ''' synth roto r2, rev-synth-01; CierreEnLoteNpcGate [whole-hung]). Every decision the library fixes when it builds or extracts a mesh reads it too
    ''' (GameAttachLaw.IsActorPiece, user decision D-S5-19: ChainOriginOf, RootLoadOf, Fo4CullPathOf, RadiusCutsDrawnOf, OutsideAttachOf,
    ''' RestTraceOf, SkinningHelper.MountedSkin); written only after the load (ApplyRenderToggleVisibility, from RevealAllShapes) they were the loose
    ''' piece's for every NPC since F7f (CierreEnLoteNpcGate [npc-assembly-fixed]; the robobrain's left lightning gun cut by a stale skin root).
    ''' The same writer as the toggles' (EscribirEnsamblajeDe over this render's table): a toggle later moves an entry, never the kind.</summary>
    Friend Sub EscribirEnsamblajeAntesDeCargar(rd As MainForm.PreviewResolutionResult)
        If rd Is Nothing OrElse rd.Shapes Is Nothing Then Return
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode capture [npc-assembly-fixed] / [cp-npc-sphere] and --mode bones [whole-hung] directed mutant: the assembly
        ' written only after the load (the order before F7i; no whole model hung).
        If NpcGateMutant.Activo("assembly-after-extract") Then Return
#End If
        Dim adj = ConstruirAdjuntos(rd)
        Dim tabla = NpcMeshCollector.TablaDeDuenosPorSlot(adj.Adjuntos, Config_App.Current.Game)
        Dim dibujado = CandidatoDibujadoDe(adj.CandidatosDeLaArma, tabla)
        For Each shape In rd.Shapes
            If shape Is Nothing Then Continue For
            EscribirEnsamblajeDe(rd, shape, tabla, ModeloCargadoDe(rd, shape, dibujado))
        Next
        EscribirElShaderDelActor(rd)
    End Sub

    ''' <summary>Skyrim SE: the state of the shader an ability keeps on the actor (Nifcontent_Class_Manolo.ActorShader) in each of its NIF: whether its box shows it, and whether the model counts in the actor's
    ''' bound - what the actor hangs with every box on, so a box does not move the texture the shader lays over it.</summary>
    Friend Sub EscribirElShaderDelActor(rd As MainForm.PreviewResolutionResult)
        If rd?.ActorShader Is Nothing Then Return
        Dim adj = ConstruirAdjuntos(rd, conTodasLasCasillas:=True)
        Dim dibujado = CandidatoDibujadoDe(adj.CandidatosDeLaArma, NpcMeshCollector.TablaDeDuenosPorSlot(adj.Adjuntos, Config_App.Current.Game))
        For Each shape In rd.Shapes.Where(Function(s) s?.NifContent?.ActorShader IsNot Nothing)
            shape.NifContent.ActorShaderShown = Toggles.RenderEffects
            shape.NifContent.InTheActorsBound = ModeloCargadoDe(rd, shape, dibujado)
        Next
    End Sub

    ''' <summary>The candidate whose mesh the engine loads for each ARMA (ApplyRenderToggleVisibility's law, one seat): the last attached whose
    ''' ARMO is the entry's that loads it (FO4 0x140359a6a, SSE 0x140218D71), else the ARMA's last attach.</summary>
    Private Shared Function CandidatoDibujadoDe(candidatosDeLaArma As Dictionary(Of UInteger, List(Of (Armo As UInteger, Cand As MainForm.MeshCandidate))),
                                                tabla As NpcMeshCollector.DuenosDeSlot) As Dictionary(Of UInteger, MainForm.MeshCandidate)
        Dim r As New Dictionary(Of UInteger, MainForm.MeshCandidate)
        For Each kvArma In candidatosDeLaArma
            Dim bCarga = NpcMeshCollector.EntradaQueCargaElModelo(tabla, kvArma.Key)
            If bCarga < 0 OrElse kvArma.Value.Count = 0 Then Continue For
            Dim armoDeLaEntrada = tabla.ArmoId(bCarga)
            Dim elegido = kvArma.Value.LastOrDefault(Function(x) x.Armo = armoDeLaEntrada).Cand
            If elegido Is Nothing Then elegido = kvArma.Value(kvArma.Value.Count - 1).Cand
            r(kvArma.Key) = elegido
        Next
        Return r
    End Function

    ''' <summary>Does the engine load the mesh of <paramref name="shape"/>'s candidate? What goes through the biped table (skin, worn items): the candidate the table draws for its ARMA
    ''' (CandidatoDibujadoDe). An art object: while one of the ARMA that name it loads its model; an ability's, always. Anything else: True.</summary>
    Private Shared Function ModeloCargadoDe(rd As MainForm.PreviewResolutionResult, shape As IRenderableShape,
                                            dibujado As Dictionary(Of UInteger, MainForm.MeshCandidate)) As Boolean
        Dim cand As MainForm.MeshCandidate = Nothing
        If Not rd.ShapeCandidate.TryGetValue(shape, cand) Then Return True
        If cand.Kind = MainForm.MeshCandidateKind.ArtObject Then Return EfectoColgado(cand, dibujado)
        If Not NpcMeshCollector.EsAdjuntoDeBiped(cand.Kind) Then Return True
        Dim elegido As MainForm.MeshCandidate = Nothing
        Return dibujado.TryGetValue(cand.ArmorAddonFormID, elegido) AndAlso elegido Is cand
    End Function

    ''' <summary>One of the ARMA that name the art object <paramref name="efecto"/> loads its model in the table of this moment (<paramref name="dibujado"/>); an ability's has no owner: always.</summary>
    Private Shared Function EfectoColgado(efecto As MainForm.MeshCandidate, dibujado As Dictionary(Of UInteger, MainForm.MeshCandidate)) As Boolean
        Return efecto.EffectOwners Is Nothing OrElse efecto.EffectOwners.Any(Function(d) dibujado.ContainsKey(d.ArmorAddonFormID))
    End Function

    ''' <summary><paramref name="shape"/> is of an art object a permanent ability shows (Skyrim SE; NpcMeshCollector.ArtObjectsDeLasHabilidades).</summary>
    Private Shared Function EsDeUnaHabilidad(rd As MainForm.PreviewResolutionResult, shape As IRenderableShape) As Boolean
        Dim c As MainForm.MeshCandidate = Nothing
        Return rd.ShapeCandidate.TryGetValue(shape, c) AndAlso c.Kind = MainForm.MeshCandidateKind.ArtObject AndAlso c.EffectOwners Is Nothing
    End Function

    ''' <summary>S5 F2.1 (A3, P-2; rev-13): THE WRITER of a shape's ActorAssembly - the fact, never the game's order (PreviewModel's
    ''' RegistrationOrder.AssemblyRank turns it into the order). A head part: its position in its list (NpcMeshCollector.HeadPartPositionsOf);
    ''' a piece through the biped table (skin, worn): the entry whose model load hangs it - ProcessAttachments walks the entries 0..41
    ''' (SSE 0x140218FB1..219218) and hangs a model the first time an entry loads it, the one EntradaQueCargaElModelo returns - or, when no
    ''' entry loads it, past the walk (ActorAssembly.EntryNeverWalked); a chunk the skeleton's connect points mount (Fallout 4's object
    ''' template): the skeleton's tree. From this render's table (the toggles decide what is attached). True when it changed.</summary>
    Private Shared Function EscribirEnsamblajeDe(rd As MainForm.PreviewResolutionResult, shape As IRenderableShape,
                                                 tabla As NpcMeshCollector.DuenosDeSlot, modeloCargado As Boolean) As Boolean
        Dim candAsm As MainForm.MeshCandidate = Nothing
        rd.ShapeCandidate.TryGetValue(shape, candAsm)
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode assembly [assembly] directed mutant: the host does not write the fact (every shape stays Loose).
        If NpcGateMutant.Activo("assembly-not-written") Then candAsm = Nothing
#End If
        If candAsm Is Nothing Then Return False
        Dim ensamblaje As ActorAssembly
        Dim posicion As Integer
        If candAsm.Kind = MainForm.MeshCandidateKind.HeadPart Then
            If Not rd.HeadPartPositions.TryGetValue(candAsm.HeadPartHdptFormID, posicion) Then
                Throw New InvalidOperationException($"ActorAssembly: head part 0x{candAsm.HeadPartHdptFormID:X8} ('{shape.ShapeName}') has no position in its list")
            End If
            ensamblaje = ActorAssembly.HeadPart(posicion)
        ElseIf candAsm.Kind = MainForm.MeshCandidateKind.Attachment Then
            ensamblaje = ActorAssembly.Skeleton
        ElseIf candAsm.Kind = MainForm.MeshCandidateKind.ArtObject Then
            ' the lowest slot that brings it: the biped creates it there, and the ones after find it made (FO4 0x140DBAC90). An ability's has none: hung after the biped's walk
            Dim ranuras = If(candAsm.EffectOwners, New List(Of MainForm.MeshCandidate)).Select(Function(d) NpcMeshCollector.EntradaQueCargaElModelo(tabla, d.ArmorAddonFormID)).Where(Function(b) b >= 0).ToList()
            ensamblaje = ActorAssembly.Effect(If(ranuras.Count = 0, ActorAssembly.EntryNeverWalked, ranuras.Min()))
        Else
            Dim entrada = If(modeloCargado, NpcMeshCollector.EntradaQueCargaElModelo(tabla, candAsm.ArmorAddonFormID), -1)
            ensamblaje = ActorAssembly.Worn(If(entrada < 0, ActorAssembly.EntryNeverWalked, entrada))
        End If
#If DEBUG Then
        ' mutant puesto-en-actor-sin-escribir (rn-02, CierreEnLoteNpcGate --mode assembly [assembly-put-on]): the NIF is not told it is on an actor
        If shape.NifContent IsNot Nothing AndAlso Not NpcGateMutant.Activo("puesto-en-actor-sin-escribir") Then shape.NifContent.PutOnAnActor = ensamblaje <> ActorAssembly.Loose
#Else
        If shape.NifContent IsNot Nothing Then shape.NifContent.PutOnAnActor = ensamblaje <> ActorAssembly.Loose      ' the same fact, for the laws that read only the NIF
#End If
        If shape.ActorAssembly = ensamblaje Then Return False
        shape.ActorAssembly = ensamblaje
        Return True
    End Function

#Region "IDisposable"

    Private _disposed As Boolean = False

    Public ReadOnly Property IsDisposed As Boolean
        Get
            Return _disposed
        End Get
    End Property

    ''' <summary>The view is over: its form closes (every editor disposes its host then).</summary>
    Public Event Released(host As NpcRenderHost)

    Public Sub Dispose() Implements IDisposable.Dispose
        If _disposed Then Return
        _disposed = True
        RaiseEvent Released(Me)

        ' Drop refs so large graphs become GC-eligible. The PreviewControl itself is owned
        ' by the host Form and is NOT disposed here.
        LastRenderedState = Nothing
        LastRenderData = Nothing
        LastSkeletonInstance = Nothing
        LastShapeToSkel = Nothing
        CurrentBaseState = Nothing

        ' HACER CURRENT EL CONTEXTO PROPIO ANTES DE BORRAR UN SOLO HANDLE GL.
        '
        ' Abajo decía que "el llamador ya tiene current el contexto dueño" y lo trataba como precondición
        ' del ciclo de vida. NINGÚN llamador lo garantiza: `EditFace_Form` invoca `_editorHost.Dispose()`
        ' justo después de `BeginTeardown()`, que no toca el contexto.
        '
        ' Los nombres GL son POR CONTEXTO, y `GenTexture` devuelve el menor libre. Con el editor de cara
        ' abierto sobre el MainForm, el latido de seguridad del MainForm hace current SU contexto cada ~1 s.
        ' Si el usuario cierra el editor justo después, estos `DeleteTexture`/`DeleteProgram` se disparan
        ' contra el contexto del MainForm y borran ids que allá pertenecen a texturas VIVAS: el preview
        ' principal pierde texturas sin ningún error, y el editor filtra las suyas de verdad.
        ' El comentario de EditFace_Form habla de "the shared GL context", pero `PreviewControl.New`
        ' construye el `GLControlSettings` SIN `SharedContext`: los contextos son independientes. La
        ' premisa de la que colgaba la precondición es falsa.
        '
        ' `EnsureContextCurrent` no hace `MakeCurrent` si ya lo está, así que en el camino sano no cuesta.
        Dim contextoListo As Boolean = False
        Try
            ' SE USA EL RETORNO, no se asume. Antes esto ponia `contextoListo = True` por el solo hecho
            ' de llamar: si `MakeCurrent` fallaba (control dispuesto entre el chequeo y la llamada, driver
            ' caido) se borraban handles creyendo que el contexto era el propio.
            If PreviewCtl IsNot Nothing Then contextoListo = PreviewCtl.EnsureContextCurrent()
        Catch ex As Exception
            ' Si el contexto ya murió (control disposed, driver caído) NO se borra nada: los handles se
            ' van con el contexto igual. Borrar a ciegas es lo único que sí puede dañar a otro contexto.
            Dim m = ex.Message
            Logger.LogLazy(Function() $"[AUDIT-TEARDOWN] no se pudo hacer current el contexto propio: {m} => NO se borra ningun handle")
        End Try
        ' [AUDIT-TEARDOWN] valida el arreglo del borrado en el contexto equivocado.
        If Logger.Enabled Then
            Dim aCtx = contextoListo
            Dim aTint = If(TintGpuCache Is Nothing, -1, TintGpuCache.Count)
            Dim aComp = (CompositorState IsNot Nothing)
            Logger.LogLazy(Function() $"[AUDIT-TEARDOWN] contextoPropioCurrent={aCtx} texturasEnTintGpuCache={aTint} compositorVivo={aComp}")
        End If

        Try
            If TintGpuCache IsNot Nothing Then
                If contextoListo Then
                    TintGpuCache.Clear()
                Else
                    ' Sin contexto no se BORRAN handles (los nombres de GL son por contexto), pero las
                    ' entradas se SUELTAN igual: cada una retiene un Texture_Loaded_Class, y dejarlas
                    ' vivas ata el diccionario entero a un host que se está muriendo.
                    TintGpuCache.OlvidarSinBorrar()
                End If
            End If
        Catch
            ' Defensive
        End Try

        ' Espejo CPU del cache de arriba: son arrays managed (sin handles GL), pero pueden ser cientos de MB
        ' a resoluciones altas, asi que se sueltan en el mismo punto del ciclo de vida.
        If TintCpuDecodeCache IsNot Nothing Then TintCpuDecodeCache.Clear()

        ' Libera los handles GL del compositor (program/VAO/VBO/FBO/texturas). El contexto propio ya se
        ' hizo current arriba; si no se pudo, no se borra nada (ver el bloque de arriba).
        ' Y SE SUELTA LA REFERENCIA PASE LO QUE PASE. Gatear TODO por `contextoListo` dejaba el
        ' `CompositorState` entero colgando del host cuando el contexto ya no estaba: sus handles GL se van
        ' con el contexto igual, pero lo ADMINISTRADO que tenga adentro no lo suelta nadie.
        Try
            If CompositorState IsNot Nothing Then
                If contextoListo Then CompositorState.Dispose()
                CompositorState = Nothing
            End If
        Catch
            ' Defensive
        End Try

        GC.SuppressFinalize(Me)
    End Sub

#End Region
End Class
