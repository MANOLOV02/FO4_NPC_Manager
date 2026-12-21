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

Public Class MainForm

    Private ReadOnly _pluginManager As PluginManager
    ''' <summary>Shared record-parse services. Single owner of the ARMO/ARMA/RACE/
    ''' HDPT/NPC_ parse caches; created once in the ctor and injected into extracted render
    ''' subsystems. Replaces the per-MainForm parse caches + GetParsed* helpers.</summary>
    Private ReadOnly _ctx As NpcRenderContext
    ''' <summary>Arma el árbol del panel «Record Details». Ver <see cref="RecordDetailsTree"/>.</summary>
    Private ReadOnly _detailsTree As RecordDetailsTree
    ''' <summary>Material / texture-set / hair-palette / color-form resolution.
    ''' Receives the shared <see cref="_ctx"/>; ApplyShapeMaterialOverrides + skin-tone
    ''' resolvers still live here.</summary>
    Private ReadOnly _materialResolver As NpcMaterialResolver
    ''' <summary>NPC visual-state resolution (template-chain traits/inventory/model, race fallbacks,
    ''' skeleton key, leveled-NPC pick). Receives the shared context + collaborators +
    ''' IoC delegates for the MainForm-resident state it can't own (gender filter, LM-skin resolver).</summary>
    Private ReadOnly _stateResolver As NpcStateResolver
    ''' <summary>Morph + pose resolution (face/body morph resolvers, FMRS face-bone transforms,
    ''' body-weight data, race height, merged pose, facial-bone regions). Skeleton
    ''' LOADING (PrepareSkeleton) + caches stay in MainForm. IoC: overlay + host-provider delegates.</summary>
    Private ReadOnly _morphPoseResolver As NpcMorphPoseResolver
    ''' <summary>FaceTint compositor EXECUTION (face-tint compose + skin SoftLight/subsurface passes,
    ''' pristine diffuse snapshot/rollback, live face-tint refresh). Owns the per-process
    ''' _tintBytesCache. The skin-override live-preview fast-path stays in MainForm (coupled to
    ''' CollectArmoCandidates) and calls back into this resolver. IoC: ctx + materialResolver +
    ''' host-provider delegate + shared _appliedPresets.</summary>
    Private ReadOnly _faceTintResolver As NpcFaceTintResolver
    ''' <summary>Mounting math (mount-delta transforms for robot
    ''' chunks/sockets onto a live SkeletonInstance, host-scoped socket resolution, synthetic-skin Pipboy).
    ''' Pure data + NiflySharp, no GL/controls. The render orchestrator (RenderCurrentStateAsync) stays in
    ''' MainForm and calls this. IoC: ctx + stateResolver.</summary>
    Private ReadOnly _mountingResolver As NpcMountingResolver
    ''' <summary>The candidate pipeline (ResolvePreviewVariant →
    ''' collect ARMO/OTFT/headpart/robot-chunk candidates → slot-conflict selection + headwear occlusion →
    ''' LoadNifShapes). Pure data + NiflySharp, no GL/controls. The render orchestrator stays in MainForm
    ''' and calls _meshCollector.ResolvePreviewVariant. IoC: ctx + materialResolver + stateResolver +
    ''' mountingResolver + Func delegates (ArmoIsPowerArmor, RaceIsPowerArmor —
    ''' shared power-armor predicates kept in MainForm because the outfit/armo-universe also uses them).</summary>
    Private ReadOnly _meshCollector As NpcMeshCollector
    ''' <summary>Skin-override live-preview fast-path (EditBody skin swap →
    ''' re-resolve TXST/MSWP in place + re-bake face tint/softlight, no VBO regen). Orchestrates
    ''' meshCollector + materialResolver + faceTintResolver over host.PreviewCtl. IoC: the three
    ''' resolvers + host-provider + shared _appliedPresets + Func delegates for ResolveLmSkinTemplate
    ''' and the live _previewRequestVersion token.</summary>
    Private ReadOnly _skinLivePreview As NpcSkinLivePreview
    ''' <summary>Todos los NPC del orden de carga. ⛔ SIEMPRE ORDENADO por <see cref="ClaveDeOrden"/>:
    ''' es una INVARIANTE de la que depende <see cref="PopulateNPCTree"/>, que agrupa por plugin y NO
    ''' reordena. Todo lo que agregue, reemplace o le cambie la clave a un elemento tiene que terminar
    ''' en <see cref="OrdenarNpcs"/>.</summary>
    Private _allNPCs As New List(Of NPC_Data)
    Private _previewControl As PreviewControl
    Private _dataPath As String = ""
    Private _assetDictionaryLoadTask As Task = Nothing
    Private ReadOnly _assetDictionaryLock As New Object()
    Private _previewRequestVersion As Integer = 0
    ''' <summary>Serializes the CPU render compute (BuildRenderPlan) across overlapping renders so two
    ''' never run concurrently on the ThreadPool. Without it, rapid NPC/outfit switches could run two
    ''' BuildRenderPlan on background threads at once, racing on shared memoization caches
    ''' (e.g. NpcMeshCollector._candidateHairSlotMaskCache). Order-dependent data (outfit pieces, slot
    ''' conflict, tints, region swaps) is computed in per-call LOCAL state so the order itself is never
    ''' interleaved; the gate additionally removes any shared-cache contention. The GL submission tail
    ''' runs on the (single) UI thread, so it needs no gate. Held only for the duration of the Task.Run.</summary>
    Private ReadOnly _renderGate As New System.Threading.SemaphoreSlim(1, 1)
    Private _templateDependencyMapCache As New Dictionary(Of UInteger, List(Of TemplateDependencyEdge))()
    Private _templateRootSourceIdsCache As New List(Of UInteger)()
    ''' <summary>Universe of ARMO FormIDs referenced as skin by any RACE.WNAM or NPC_.WNAM in the
    ''' load order. Populated once after ParseAllNPCs and consumed by EditBody's NPC.WNAM combo
    ''' filter. Excludes pure outfit ARMOs because no record in the load order points to them as
    ''' skin — a cheap and engine-faithful way to narrow the candidate pool.</summary>
    Private _skinArmoUniverse As New HashSet(Of UInteger)()
    ''' <summary>Universe of OTFT FormIDs in the load order. Populated once in RebuildTreeModelCache;
    ''' consumed by the Edit Outfit picker (NPC.DOFT override). The per-race/gender filter
    ''' (<see cref="GetOutfitCandidates"/>) runs over this set, expanding each OTFT deterministically
    ''' via OutfitResolver.EnumerateAllTerminalArmos and checking per-ARMA race+gender validity.</summary>
    Private _outfitUniverse As New HashSet(Of UInteger)()

    ' --- Manual multi-select for the NPC tree (WinForms TreeView has no native multi-select) ---
    ''' <summary>NPC FormIDs currently multi-selected in the tree. Keyed by FormID so an NPC that
    ''' appears under several nodes (its plugin group + every LVLN that lists it) highlights
    ''' everywhere at once and batch ops dedup naturally. Drives the highlight in
    ''' <see cref="TreeViewNPCs_PintarFila"/> and the random render pick.</summary>
    Private ReadOnly _selectedNpcFormIDs As New HashSet(Of UInteger)()
    ''' <summary>FormID of the NPC actually being rendered out of the selection (the random pick, or
    ''' the single selected one). Painted with the full highlight; the rest of the set gets a paler
    ''' one so the user can see which member was rolled.</summary>
    Private _currentRandomPickFormID As UInteger = 0UI
    ''' <summary>FormID whose detail tree was just built by <see cref="TreeViewNPCs_FilaEnfocada"/>.
    ''' Lets the debounced render skip the redundant rebuild for the single-select case (AfterSelect
    ''' already populated it). 0 = none pending; consumed-and-cleared in
    ''' <see cref="RenderFromCurrentSelection"/> so it suppresses ONLY the one render that follows
    ''' a selection — any later re-render of the same NPC still repopulates fresh.</summary>
    Private _detailsAfterSelectFormID As UInteger = 0UI
    ' ⛔ ACA VIVIA `_multiSelectBrush`, "pale highlight brush for non-picked members of a
    ' multi-selection". Se DECLARABA y se LIBERABA en MainForm_FormClosing, pero no se le asignaba nada
    ' en todo el archivo: resto del owner-draw del TreeView viejo. El tono suave de la multi-seleccion
    ' lo da `ColoresDelArbol.SeleccionSuave` via `EstiloDeFila.Fondo`.
    ''' <summary>FormIDs the tree context menu acts on (the multi-selection when the right-click
    ''' lands inside it, else just the clicked NPC). Set in <see cref="TreeViewNPCs_FilaClickeada"/>.</summary>
    Private ReadOnly _contextMenuTargets As New List(Of UInteger)()
    ''' <summary>Debounce timer: coalesces rapid selection changes so the heavy render fires once
    ''' after the selection settles (same pattern as Wardrobe Manager's source/target lists).</summary>
    Private WithEvents _selectionDebounceTimer As New System.Windows.Forms.Timer With {.Interval = 180}
    ''' <summary>Cache of GetOutfitCandidates results keyed by (race, isFemale). The deterministic
    ''' OTFT→ARMO expansion + ARMA parse is the costly part, so the first picker-open per race/gender
    ''' pays it and subsequent opens are instant. Cleared whenever the universe is rebuilt.</summary>
    Private _outfitCandidateCache As New Dictionary(Of (Race As UInteger, Female As Boolean), List(Of (FormID As UInteger, DisplayName As String)))
    ''' <summary>Cache of "does (race, gender) have ANY valid outfit?" — drives the Edit Outfit button
    ''' enable so it isn't lit for races with zero compatible outfits (creatures, robots, some
    ''' children). Cheaper than the full list (early-exits on the first match) and cached so the
    ''' render-complete gate doesn't re-scan. Cleared whenever the universe is rebuilt.</summary>
    Private _outfitAvailabilityCache As New Dictionary(Of (Race As UInteger, Female As Boolean), Boolean)
    ''' <summary>Cache of selectable ARMO ITEMS (armor/clothing pieces) for the Edit Outfit "Create"
    ''' tab, keyed by (race, gender). Each entry is (FormID, DisplayName, SlotMask). The full ARMO
    ''' sweep + per-ARMA race/gender resolution is the costly part, so the first Create-tab-open per
    ''' race/gender pays it and the rest are instant. Cleared on plugin reload.</summary>
    Private _armoItemCandidateCache As New Dictionary(Of (Race As UInteger, Female As Boolean), List(Of (FormID As UInteger, DisplayName As String, SlotMask As UInteger, Plugin As String)))
    ''' <summary>Cache of the RECORD-derived skin-ARMO candidates for the WNAM combo, keyed by (race, gender).
    ''' Only the <see cref="_skinArmoUniverse"/> sweep (parse + SkinArmoQualifies per ARMO) is cached — the
    ''' dirty ARMO drafts are appended FRESH on every call (they change as the user authors them). The ARMO/ARMA
    ''' parses it relies on are globally cached (<see cref="NpcRenderContext.GetParsedArmo"/>/GetParsedArma), so
    ''' the record portion is stable between reloads. Cleared beside <see cref="_armoItemCandidateCache"/>.</summary>
    Private _skinArmoCandidateCache As New Dictionary(Of (UInteger, Boolean), List(Of (FormID As UInteger, DisplayName As String)))
    ''' <summary>Outfits authored in the Edit Outfit "Create" tab — drafts that live here (process
    ''' scope, survive NPC selection changes) until the Save dialog's "Save new outfits" persists
    ''' them. New drafts get a provisional FormID (<see cref="Borradores.FormIdAltoDeBorrador"/>)
    ''' allocated from <see cref="_nextDraftObjIndex"/>; the render/Browse/writer resolve them via
    ''' <see cref="TryGetOutfitDraft"/>. Cleared on plugin reload (RebuildTreeModelCache).</summary>
    Private ReadOnly _outfitDrafts As New List(Of OutfitDraft)
    ''' <summary>Author-built leveled lists (LVLI drafts) — same lifetime/scope as <see cref="_outfitDrafts"/>;
    ''' provisional FormIDs from the SAME <see cref="AllocateDraftFormID"/> counter so OTFT and LVLI drafts
    ''' never collide. Resolved via <see cref="TryGetLeveledListDraft"/>. Cleared on plugin reload.</summary>
    Private ReadOnly _leveledListDrafts As New List(Of LeveledListDraft)
    ''' <summary>Armor (ARMO) drafts authored in the (future) ARMA/ARMO/MSWP editor — same lifetime/scope as
    ''' <see cref="_outfitDrafts"/>; provisional FormIDs from the SAME <see cref="AllocateDraftFormID"/> counter
    ''' so OTFT/LVLI/ARMA/ARMO/MSWP drafts NEVER collide (cross-refs between draft kinds must resolve). The
    ''' saver (Phase 2e) emits the transitive closure of ARMO drafts reachable from emitted outfits/leveled
    ''' lists (plus dirty standalone / WNAM-skin-referenced drafts), pulling their ARMA + MSWP draft refs.</summary>
    Private ReadOnly _armoDrafts As New List(Of ArmoDraft)
    ''' <summary>Armor Addon (ARMA) drafts — same lifetime/scope and shared FormID counter as
    ''' <see cref="_outfitDrafts"/>. Pulled into a save (saver Phase 2f) when a needed ARMO draft references
    ''' them via ArmorAddons; their material-swap refs pull in MSWP drafts.</summary>
    Private ReadOnly _armaDrafts As New List(Of ArmaDraft)
    ''' <summary>Material Swap (MSWP) drafts — same lifetime/scope and shared FormID counter as
    ''' <see cref="_outfitDrafts"/>. Pulled into a save (saver Phase 2g) when a needed ARMO/ARMA draft
    ''' references them via a material-swap FormID.</summary>
    Private ReadOnly _mswpDrafts As New List(Of MswpDraft)
    ''' <summary>Head parts propias (HDPT drafts) — misma vida y mismo contador de FormID provisional que
    ''' <see cref="_outfitDrafts"/>. Entran a un guardado por la clausura de la fase de HDPT: las
    ''' referenciadas por el <c>PNAM</c> de un NPC guardado, más las que otro HDPT emitido declare en su
    ''' <c>HNAM</c> (⛔ arista de una clase a SÍ MISMA — la SEGUNDA del árbol: la primera es LVLI, y su
    ''' clausura con visitados de <c>NpcOverrideSaver.vb:891-899</c> es el molde. 89 % de los HDPT de FO4
    ''' declaran extras).</summary>
    Private ReadOnly _hdptDrafts As New List(Of HdptDraft)
    ''' <summary>Conjuntos de texturas propios (TXST drafts). Los referencia el <c>TNAM</c> de un HDPT
    ''' —que en los ojos ES la diffuse— y los dos campos de skin texture de un ARMA.</summary>
    Private ReadOnly _txstDrafts As New List(Of TxstDraft)
    ''' <summary>Listas de formularios propias (FLST drafts). Las referencia el <c>RNAM</c> de un HDPT
    ''' («en qué razas es válido») y el swap-list de skin de un ARMA.</summary>
    Private ReadOnly _flstDrafts As New List(Of FlstDraft)
    ''' <summary>Next object index (low 3 bytes, ≥0x800 by the FO4 new-record convention) for
    ''' a provisional draft FormID. SHARED across ALL draft kinds (OTFT/LVLI/ARMA/ARMO/MSWP) so the
    ''' provisional sentinels are globally unique and cross-references between drafts never collide.</summary>
    Private _nextDraftObjIndex As UInteger = &H800UI
    ''' <summary>Parsed F4SE LooksMenu skin templates loaded from
    ''' Data\F4SE\Plugins\F4EE\Skin\&lt;mod&gt;\skin.json and Data\F4SE\Plugins\F4EE\Skin\Loose\*.json.
    ''' Mirrors the bundle structure of f4ee/SkinInterface.cpp:490-621 (id+name+gender+sort + per-gender
    ''' face TXST / head HDPT / rear HDPT + skin ARMO). Populated once after plugin load.</summary>
    Private _lmSkinTemplates As New List(Of LmSkinTemplate)()
    ' ⛔ Nace sobre una lista VACIA, no en Nothing: si alguien resuelve un id antes de que el catalogo
    ' se cargue, la respuesta correcta es "no esta", no una excepcion.
    Private _resolverLmSkin As NpcRecordOverlay.ResolveLmSkinTemplateDelegate =
        LmSkinTemplateLoader.Resolvedor(New List(Of LmSkinTemplate)())
    ''' <summary>The F4SE LooksMenu body-overlay ("tattoo") templates, loaded and merged exactly as
    ''' <c>OverlayInterface::LoadOverlayMods</c> does (see <see cref="OverlayTemplateCache"/>). Populated after plugin
    ''' load by <see cref="BuildOverlayTemplateCache"/>.</summary>
    Private ReadOnly _overlayTemplates As New OverlayTemplateCache()
    ''' <summary>NPCs directly placed in the world via ACHR records (unique characters).</summary>
    Private _directlyPlacedNPCFormIDs As New HashSet(Of UInteger)()
    ''' <summary>NPCs that appear in the game world: placed in CELLs (ACHR) or in LVLN encounter lists.</summary>
    Private _npcsInGameWorld As New HashSet(Of UInteger)()
    ''' <summary>NPCs that are referenced as template source (TPLT/TPTA) by other NPCs.</summary>
    Private _npcsUsedAsTemplates As New HashSet(Of UInteger)()
    ''' <summary>Final LVLNs: leveled NPC lists that are NOT nested inside another LVLN.</summary>
    Private _finalLVLNFormIDs As New List(Of UInteger)()
    ''' <summary>Parsed LVLN data cache keyed by FormID.</summary>
    Private _lvlnDataCache As New Dictionary(Of UInteger, Canon.ILvln)()
    ''' <summary>Pre-computed leaf NPC FormID list per LVLN, from THE seat (`NpcTemplateHelpers.EntradasDelRegistro`
    ''' (all the entries of the record): distinct, in file order; 1-oct-2026 unification). Recursive descent into
    ''' nested LVLNs is resolved during cache warmup (BuildNPCClassification) so the tree
    ''' rebuild path doesn't do per-keystroke recursion + per-entry _pluginManager.GetRecord
    ''' lookups. Invalidation: BuildNPCClassification clears + repopulates. Save ESP doesn't
    ''' mutate LVLN data → cache stays valid across saves.</summary>
    Private _lvlnLeavesCache As New Dictionary(Of UInteger, List(Of UInteger))()
    ''' <summary>Pre-computed lowercase searchable text per NPC FormID. Concatenates the 6 fields
    ''' MatchesNpcFilter compares against (ToString, EditorID, FullName, PluginName, FormID hex)
    ''' so per-keystroke filter becomes ONE IndexOf instead of 6 + a String() allocation.
    ''' Invalidation: rebuilt in BuildNPCClassification. Save ESP changes PluginName for a single
    ''' NPC → entry gets rebuilt via InvalidateNpcSearchCache.</summary>
    Private _npcSearchableCache As New Dictionary(Of UInteger, String)()
    ''' <summary>Etiqueta del nodo por FormID ("FullName (EditorID, FormID)", con alternativas).
    ''' <para>⛔ SÍ cambia después de la carga: el readback del Save y el editor de NPC le cambian el
    ''' nombre a un record ya cargado, y los dos tienen que refrescar este cache vía
    ''' <see cref="RefrescarCachesDerivados"/>, junto con el texto buscable y la clave de orden (salen
    ''' de los mismos campos).</para></summary>
    Private _npcDisplayLabelCache As New Dictionary(Of UInteger, String)()

    ''' <summary>Clave con la que se ORDENA la lista, por FormID. Es exactamente
    ''' <c>NPC_Data.ToString()</c>, precalculada.
    ''' <para>Existe porque la clave se leia VIVA en los dos sitios que ordenan, y leerla no es
    ''' gratis: <c>ToString()</c> lee <c>Record.Name</c>, o sea una resolucion de ruta sobre el arbol
    ''' del record. El orden de <c>_allNPCs</c> hace ~2 lecturas por comparacion (unas 107 mil para
    ''' 4.473 NPC), y <c>PopulateNPCTree</c> vuelve a ordenar EN CADA repoblado: cada tecla del
    ''' buscador, cada checkbox de categoria y cada Save.</para>
    ''' <para>Se llena y se invalida en los MISMOS tres sitios que
    ''' <see cref="_npcDisplayLabelCache"/>, que tiene el mismo contrato de frescura: el barrido de
    ''' <c>RebuildTreeModelCache</c>, el <c>Clear</c> de <c>BuildNPCClassification</c> y el refresco
    ''' por NPC del readback del Save. Quien no este en el cache cae a leer el valor vivo, asi que
    ''' una ausencia da el mismo orden, no uno distinto.</para></summary>
    Private _npcSortKeyCache As New Dictionary(Of UInteger, String)()

    ''' <summary>La clave de orden de un NPC: la del cache, o la viva si no esta.</summary>
    Private Function ClaveDeOrden(n As NPC_Data) As String
        If n Is Nothing Then Return ""
        Dim k As String = Nothing
        If _npcSortKeyCache.TryGetValue(n.FormID, k) Then Return k
        Return TextoDeLaFila(n)
    End Function

    ''' <summary>QUE es la clave de orden. Un solo sitio: el plan contempla —y por ahora
    ''' descarta— un desempate por FormID; el día que se agregue, hay que actualizarlo en los tres
    ''' call-sites que llenan <see cref="_npcSortKeyCache"/> o la lista queda ordenada con dos leyes
    ''' distintas sin ningún aviso.</summary>
    Private Sub SembrarClaveDeOrden(npc As NPC_Data)
        If npc Is Nothing Then Return
        ' ⛔ Con el nombre de la FILA (punto 12 y decision del usuario 1-oct-2026): el heredado ya no se le escribe al
        ' record, y un heredero de lista ordena por su conjunto de nombres, que es lo que muestra.
        _npcSortKeyCache(npc.FormID) = TextoDeLaFila(npc)
        ' Va JUNTO con la clave, no aparte: los dos salen del record y el filtro los pide en la misma
        ' pasada. Sembrarlos en sitios distintos es la forma de que uno quede fresco y el otro no.
        _npcHeredaAparienciaCache(npc.FormID) = NpcTemplateHelpers.NpcInheritsVisualAppearance(npc)
    End Sub

    ''' <summary>Si el NPC HEREDA su apariencia de una plantilla, por FormID.
    ''' <para>Sale de leer las banderas de plantilla del ACBS, que es una resolucion de ruta sobre el
    ''' arbol del record — y el filtro de categorias la pedia para los 4.473 NPC en cada repoblado, o sea
    ''' en cada tecla del buscador. Cambia con las mismas ediciones que la clave de orden, asi que se
    ''' siembra y se invalida en el MISMO sitio: separarlos es la forma de que uno quede fresco y el otro
    ''' no.</para></summary>
    Private _npcHeredaAparienciaCache As New Dictionary(Of UInteger, Boolean)()

    ''' <summary>Si el NPC hereda apariencia: el del cache, o el vivo si no esta.</summary>
    Private Function HeredaApariencia(n As NPC_Data) As Boolean
        If n Is Nothing Then Return False
        Dim v As Boolean
        If _npcHeredaAparienciaCache.TryGetValue(n.FormID, v) Then Return v
        Return NpcTemplateHelpers.NpcInheritsVisualAppearance(n)
    End Function


    ''' <summary>Deja `_allNPCs` en el orden en que el arbol lo muestra. Es una INVARIANTE, no una
    ''' conveniencia: `PopulateNPCTree` agrupa por plugin y `GroupBy` conserva el orden de la fuente, asi
    ''' que mientras esto valga el arbol no tiene que reordenar nada al repoblar — y reordenaba los 4.473
    ''' NPC en CADA tecla del buscador, grupo por grupo.
    ''' <para>Todo lo que mueve la clave de un NPC —renombrarlo, revertir un override, borrar un record
    ''' nuevo— tiene que pasar por aca. Son acciones del usuario, una por vez; el buscador no.</para></summary>
    Private Sub OrdenarNpcs()
        _allNPCs.Sort(Function(a, b) String.Compare(ClaveDeOrden(a), ClaveDeOrden(b), StringComparison.OrdinalIgnoreCase))
    End Sub

    ''' <summary>Rehace los TRES caches que se derivan del record de un NPC: el texto que busca el
    ''' filtro, la etiqueta del nodo y la clave de orden.
    ''' <para>Van juntos porque salen de los mismos campos —FullName y EditorID— y porque el que se
    ''' olvide deja la lista mostrando una cosa y ordenando por otra. Lo llaman los dos caminos que
    ''' mutan un record ya cargado: el readback del Save y el editor de NPC.</para>
    ''' <para>⛔ Ese "los dos caminos" era MENTIRA hasta 2026-08-22: el readback RE-IMPLEMENTABA los tres
    ''' refrescos inline en vez de llamar acá, o sea la misma ley escrita dos veces. Fue por esa puerta
    ''' que entró el defecto del label viejo. Ahora sí son dos call sites de esta función.</para>
    ''' <para><paramref name="ordenarAhora"/> existe sólo para el readback, que procesa N NPC en un bucle:
    ''' ordenar por cada uno sería O(n log n) N veces. Pasa False y ordena UNA vez al salir. El default
    ''' es True para que el camino de a uno no se pueda olvidar de ordenar.</para></summary>
    ''' <para>El identificador sale SIEMPRE de `npc.FormID`: recibirlo aparte permitia que la etiqueta y
    ''' el texto buscable cayeran en una entrada y la clave de orden en OTRA, y entonces la lista se
    ''' ordenaria con una clave que no es la de ese NPC.</para>
    ''' <para>⛔ RONDA 6 (rev-20 resto): <paramref name="resembrarClaveDeOrden"/> = False rehace SOLO el texto buscable y
    ''' la etiqueta, sin tocar la clave de orden ni ordenar. Lo usa el refresco del nombre heredado al publicar
    ''' (<see cref="RefrescarNombreHeredadoDe"/>), que no repuebla el arbol: resembrar la clave ahi dejaba `_allNPCs` en un
    ''' orden y el arbol en otro. Antes ese llamador copiaba a mano las dos lineas de esta sede.</para>
    Private Sub RefrescarCachesDerivados(npc As NPC_Data, Optional ordenarAhora As Boolean = True,
                                         Optional resembrarClaveDeOrden As Boolean = True)
        If npc Is Nothing Then Return
        Dim fid = npc.FormID
        _npcSearchableCache(fid) = NpcDisplayHelpers.BuildNpcSearchableText(npc, NombreDeLaFila(npc))
        _npcDisplayLabelCache(fid) = NpcDisplayHelpers.BuildNpcDisplayLabel(npc, NombreDeLaFila(npc))
        If Not resembrarClaveDeOrden Then Return
        SembrarClaveDeOrden(npc)
        If ordenarAhora Then OrdenarNpcs()   ' la clave de este NPC acaba de cambiar
    End Sub

    Private _pendingTreeFilter As String = ""
    Private WithEvents SearchDebounceTimer As New System.Windows.Forms.Timer()

    ''' <summary>pre-S7 F1-H7 (propuesta_pre_s7.md §2.10.8, «un solo dueño de los datos de la carga»): the task of the load, the
    ''' <c>Task.Run(ParseAllNPCs)</c> of <see cref="LoadDataAsync"/> (Nothing before it starts). While it runs the NPC universe
    ''' (<c>_allNPCs</c>, the session cache <c>_ctx.NpcCache</c>, the sort keys and the tree model's caches) belongs to that thread:
    ''' <see cref="CargaEnCurso"/>. It is the task of <c>Task.Run</c>, not of the <c>Async Sub</c>: a harness seam waits for it
    ''' (<see cref="EsperarLaCargaParaArnes"/>) on a thread that may not pump messages, where the continuation of the <c>Async Sub</c>
    ''' would never run.</summary>
    Private _tareaDeCarga As Task = Nothing

    ''' <summary>F1-H7 (§2.10.8 medido): the owner of this form's load universe (<see cref="UniversoDeLaCarga"/>): in Debug every reader
    ''' of the universe counts its entry while <see cref="CargaEnCurso"/> and it does not come from the load itself.</summary>
    Private ReadOnly _duenoDelUniverso As New UniversoDeLaCarga.Dueno(Function() CargaEnCurso)

    ''' <summary>The load is running: its task exists and has not finished. Read on the UI thread; the task's completion orders the
    ''' load thread's writes before the read that sees it finished (the same order the <c>Await</c> gives).</summary>
    Private ReadOnly Property CargaEnCurso As Boolean
        Get
            Return _tareaDeCarga IsNot Nothing AndAlso Not _tareaDeCarga.IsCompleted
        End Get
    End Property

    ''' <summary>The filter of the last <see cref="PopulateNPCTree"/> asked for (on the UI thread). With the load running the tree is
    ''' not built (<see cref="PopulateNPCTree"/> keeps the filter and returns); when the load ends <see cref="LoadDataAsync"/> builds it
    ''' with this one, so what the user typed or ticked during the load is not lost (before F1-H7 it repopulated with no filter).</summary>
    Private _ultimoFiltroPedido As String = ""

    ''' <summary>F1-H7: the continuation of <see cref="LoadDataAsync"/> finished (the tree was rebuilt with the last filter).</summary>
    Private _cargaRepoblada As Boolean = False

    ''' <summary>F1-H7 (rv-39, «D-arnés»): a harness seam that touches the NPC universe waits for the load's task first. Gates build
    ''' <c>New MainForm</c>, which starts the real load in the pool, and call their seams right away; without this a seam ran beside the
    ''' load (two <c>ParseAllNPCs</c> at once on the same list). A finished (or never started) load returns at once; a failed one rethrows
    ''' its exception to the caller.</summary>
    Private Sub EsperarLaCargaParaArnes()
        Dim t = _tareaDeCarga
        If t IsNot Nothing Then t.GetAwaiter().GetResult()
    End Sub

#If DEBUG Then
    ''' <summary>DEBUG ONLY (F1-H7, EstadoAbGate [carga-con-ui]): how many <see cref="ParseAllNPCs"/> run now, and the most that ever ran
    ''' at once on this form.</summary>
    Private _parseAllNpcsEnCurso As Integer = 0
    Private _parseAllNpcsMaximo As Integer = 0

    ''' <summary>⛔ Costura de arnes (F1-H7, §2.10.8 medido): how many entries of a reader of the load's universe ran while the load ran
    ''' (<see cref="UniversoDeLaCarga"/>: every reader of the census counts its entry, after its guard if it has one). Does not wait.</summary>
    Friend ReadOnly Property LecturasDelUniversoConLaCargaParaArnes As Integer
        Get
            Return _duenoDelUniverso.Toques().Sum(Function(kv) kv.Value)
        End Get
    End Property

    ''' <summary>⛔ Costura de arnes (F1-H7): those entries, reader by reader, in ordinal order. Does not wait.</summary>
    Friend ReadOnly Property ToquesDelUniversoConLaCargaParaArnes As IReadOnlyList(Of KeyValuePair(Of String, Integer))
        Get
            Return _duenoDelUniverso.Toques()
        End Get
    End Property

    ''' <summary>⛔ Costura de arnes (F1-H7): the load is running (<see cref="CargaEnCurso"/>). Does not wait: it reports.</summary>
    Friend ReadOnly Property CargaEnCursoParaArnes As Boolean
        Get
            Return CargaEnCurso
        End Get
    End Property

    ''' <summary>⛔ Costura de arnes (F1-H7): the continuation of the load finished, the tree rebuilt with the last filter. Does not wait.</summary>
    Friend ReadOnly Property CargaRepobladaParaArnes As Boolean
        Get
            Return _cargaRepoblada
        End Get
    End Property

    ''' <summary>⛔ Costura de arnes (F1-H7): the most <see cref="ParseAllNPCs"/> that ran at once on this form. Does not wait.</summary>
    Friend ReadOnly Property ParseAllNpcsMaximoSimultaneosParaArnes As Integer
        Get
            Return Threading.Volatile.Read(_parseAllNpcsMaximo)
        End Get
    End Property

    ''' <summary>⛔ Costura de arnes (F1-H7): the search box's debounce is armed (a <see cref="PopulateNPCTree"/> of the text typed is still
    ''' to come). Does not wait.</summary>
    Friend ReadOnly Property BusquedaPendienteParaArnes As Boolean
        Get
            Return SearchDebounceTimer.Enabled
        End Get
    End Property
#End If

    ''' <summary>Advanced-filter facet resolver. Created the FIRST time a query actually carries a
    ''' facet token and never before: a session that only ever uses the plain search box pays nothing
    ''' for this feature — no memory, no record reads, no startup work. See NpcFilterIndex for the
    ''' rest of the cost model.</summary>
    Private _filterIndex As NpcFilterIndex = Nothing

    ''' <summary>Cache of NPC_Manager auto-generated plugins on disk (TES4.CNAM matches the
    ''' canonical author string). Populated lazily the first time the user opens the Save ESP
    ''' dialog, then invalidated/updated by the Save handler when a new plugin is written or
    ''' an existing one is updated. Avoids re-scanning Data\ (which can take 1-2 seconds with
    ''' many plugins) every time the dialog opens.
    ''' Nothing = not yet scanned. Empty list = scanned, no auto-gen plugins found.</summary>
    Private _autoGenPluginsCache As List(Of SaveEsp_Form.ExistingPlugin) = Nothing

    ' Deferred face tint application — the texture cache is async (Render.vb queues uploads
    ' and processes them per-frame), so when ApplyFaceTintOverlay runs right after RenderShapes
    ' the face diffuse texture may not be in Textures_Dictionary yet. The polling timer plus
    ' its state and attempts counter live on _renderHost so the editor previews (future phase)
    ' can run their own deferral without stomping the main preview.


    ''' <summary>Memoized chargen-TRI morph-name sets keyed by the normalized mesh-prefixed TRI path.
    ''' RenderCurrentStateAsync parses the face chargen TRI after each render to publish the morph
    ''' names EditFace uses for slider filtering + the Edit Face button gate. Most actors of a race
    ''' share the same TRI (BaseFemale/MaleHeadChargen.tri), so without this the same BA2 decompress +
    ''' TriHeadParser ran on the UI thread on every render. A miss (empty set) is cached too so a
    ''' missing TRI isn't re-probed. Same lifetime as the parse caches; cleared by
    ''' <see cref="InvalidateParseCaches"/>.</summary>
    Private ReadOnly _faceTriMorphNamesCache As New System.Collections.Concurrent.ConcurrentDictionary(Of String, HashSet(Of String))(StringComparer.OrdinalIgnoreCase)

    ''' <summary>Base-skeleton BYTE caches keyed by (race, gender), shared across the per-ARMA
    ''' PrepareSkeleton calls of a single render. PrepareSkeleton re-loads the HKX / BPTD / face
    ''' skeleton bytes for every distinct ARMA — but those bytes depend only on (race, gender), so
    ''' the loads are identical across ARMAs. Memoizing collapses N loads to 1. Same lifetime as the
    ''' parse caches above (dies with the load order; cleared by <see cref="InvalidateParseCaches"/>).
    ''' A Nothing value ("no such skeleton for this race/gender") is memoized natively by
    ''' ConcurrentDictionary.GetOrAdd, so a miss isn't re-loaded on the next ARMA.
    ''' <para>⛔ Los bytes del BPTD.MODL YA NO ESTÁN ACÁ: se fueron a
    ''' <see cref="NpcRenderContext.BptdSkeletonBytesCached"/>. Tenían DOS dueños —esta caché para el
    ''' render y NINGUNA para los dos call sites del montaje viejo, retirado en pre-S7 paso 4—, que es la misma
    ''' ley escrita dos veces y aplicada en un solo lado: el selector de atuendos pagaba 6,1–11,3 ms de
    ''' re-parseo por prenda porque su camino no pasaba por acá. Si aparece otro consumidor de esos
    ''' bytes, va al contexto; no se reabre una segunda caché.</para>
    ''' <para>pre-S7 paso 5 (unit 21, rev-03): the rig's bytes are keyed by the RIG's path, and the project's rig path by the project
    ''' (<see cref="_rigDelProyectoCache"/>): the rig follows the law's project (the animation sex), not (race, raw sex). The face's stay
    ''' by (race, raw sex): the face is the 3D's, not the graph's.</para></summary>
    Private ReadOnly _skelHkxBytesCache As New System.Collections.Concurrent.ConcurrentDictionary(Of String, Byte())(StringComparer.OrdinalIgnoreCase)
    ''' <summary>pre-S7 paso 5: the rig path of a behavior project (project → character → rigName, BehaviorClipEnumerator.ResolveHavokSkeleton).</summary>
    Private ReadOnly _rigDelProyectoCache As New System.Collections.Concurrent.ConcurrentDictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly _skelFaceBytesCache As New System.Collections.Concurrent.ConcurrentDictionary(Of (Race As UInteger, Female As Boolean), Byte())()

    ''' <summary>Clear the FormID-keyed parse caches (RACE / HDPT) and the (race,gender) skeleton-byte
    ''' caches, plus the bulk-parsed NPC universe. Call whenever the PluginManager / FilesDictionary is
    ''' (re)built or the plugin set changes — otherwise a stale parse from the previous load order would
    ''' survive. The NPC cache is cleared too so a re-parse repopulates it from the current record set.</summary>
    Private Sub InvalidateParseCaches()
        ' Record-parse caches (ARMO/ARMA/RACE/HDPT/NPC_) live in the shared NpcRenderContext now;
        ' it clears all of them together. The skeleton-byte + chargen-TRI caches are render-specific
        ' and still owned here.
        ' La caché de bytes del BPTD.MODL la limpia _ctx.InvalidateParseCaches() de arriba: se mudó al
        ' contexto para tener UN dueño (ver la declaración de _skelHkxBytesCache).
        _ctx.InvalidateParseCaches()
        _skelHkxBytesCache.Clear()
        _rigDelProyectoCache.Clear()
        _skelFaceBytesCache.Clear()
        _faceTriMorphNamesCache.Clear()
        ' Anim-clip cache is keyed by race FormID (+gender) — those can collide across plugin sets, so a
        ' reload must drop it too (consistent with the FormID-keyed caches above). This does NOT force a
        ' synchronous re-enumeration: within a fixed load order InvalidateParseCaches never runs again, and
        ' on an actual reload PreloadAnimRacesInBackground re-warms the distinct races OFF the UI thread
        ' right after ParseAllNPCs — the expensive ~16 s behavior walk never blocks the user.
        _animRaceCache.Clear()
        ' El memo por ARCHIVO de animacion vive en la libreria y es compartido entre razas; muere
        ' aca por la misma razon que el de arriba: la misma ruta puede resolver a otros bytes.
        BehaviorClipEnumerator.LimpiarMemoDeArchivos()
        ' pre-S7 paso 8: the skeleton files' names skee reads its bases from (SkeeNodeTransformLaw), by path
        SkeeNodeTransformLaw.OlvidarEsqueletos()
        ' Per-process TRI parse caches (Shared in the resolvers): same lifetime contract — kept across a
        ' session (no re-parse while browsing) but dropped on a load-order change so a stale parse from a
        ' path that now resolves to different bytes is discarded and the parsed geometry (MBs each) is freed.
        NpcMorphResolver.ClearCaches()
        BodySlideTriResolver.ClearCaches()
        ' Caches del compositor de facetint SSE (capas por raza, máscaras decodificadas por (path, tamaño) y
        ' fuentes por (path, target), CLFM): su propio comentario dice "call on FilesDictionary rebuild" pero
        ' NADIE lo llamaba — un reload del load order dejaba máscaras/capas stale de la sesión anterior. Mismo
        ' contrato que los ClearCaches de arriba.
        ' ACÁ se sueltan los CUATRO, incluidos los de RECORD (capas por raza, CLFM), porque un cambio de
        ' load order puede cambiar los récords mismos. Los dos de TEXTURA además tienen una vida MÁS CORTA
        ' encima de ésta: ClearFaceTintCaches los suelta en cada cambio de NPC raíz (ver
        ' SseFaceTintComposer.ClearTextureCaches) para que la app no acumule memoria navegando. Las dos vidas
        ' conviven: ésta es el techo, aquélla el piso.
        SseFaceTintComposer.ClearCaches()
    End Sub

    ' _renderHost.TintGpuCache, _renderHost.PristineDiffusePixels and the PristinePixels nested class moved to
    ' NpcRenderHost so each preview surface owns its own caches.

    ' HDPT.DATA mapea sus flags POR POSICIÓN dentro del array de bits, no por el valor
    ' literal. Posiciones reales:
    '   bit 0 (0x01) Playable, bit 1 (0x02) Male, bit 2 (0x04) Female,
    '   bit 3 (0x08) IsExtraPart, bit 4 (0x10) UseSolidTint, bit 5 (0x20) UsesBodyTexture.
    ''' <summary>NO USAR como gate del solid tint. Se conserva sólo por documentar el mapeo posicional
    ''' de los flags. El gate real, MEDIDO, es `HDPT.CNAM &lt;&gt; 0`: ninguna de las 5 HDPT con CNAM en vanilla+DLC
    ''' tiene este flag seteado y el CK usó el CNAM igual. Ver MainForm.MeshCandidate.UseSolidTint.</summary>
    Friend Const HeadPartFlagUseSolidTint As Byte = &H10
    ''' <summary>Flag bit at position 3 of HDPT.DATA — "Is Extra Part" (entry 4 of the flags'
    ''' positional array). Set on HDPTs that are
    ''' addons referenced via another HDPT's HNAM (eyelashes, hairlines, etc.) rather than
    ''' standalone parts. CharGenInterface.cpp:96 filters these out when serializing a preset.</summary>
    ' ⛔ ACÁ HABÍA `HeadPartFlagIsExtra As Byte = &H8`, la TERCERA copia del mismo bit. El
    ' esquema lo declara con nombre — `IHdpt.FlagsIsExtraPart`, «Bit 3 de DATA\Flags» — y el resto
    ' del árbol lo usa así. Una constante a mano que repite lo que el formato declara es
    ' duplicación CON EL ESQUEMA: el día que el esquema cambie, la copia contesta el valor viejo.
    Private Const HeadPartTypeFace As Integer = 1
    Private Const HeadPartTypeEyes As Integer = 2
    Friend Const HeadPartTypeHair As Integer = 3
    Friend Const HeadPartTypeFacialHair As Integer = 4
    Private Const HeadPartTypeHeadRear As Integer = 9

    ' Head-part occlusion is per-NPC and RACE-driven, NOT a fixed slot set, y además NO es una unión: cada
    ' canal de la RACE.DATA (A face-cull, B pelo, C vello facial) se aplica a un TIPO distinto de head-part.
    ' ResolvePreviewVariant deja los tres crudos en HeadFaceCullMask / HeadHairSlotMask / HeadFacialHairMask,
    ' y NpcRenderHost.ApplyRenderToggleVisibility le pide a NpcMeshCollector.HeadPartChannelMask el canal que
    ' corresponde al tipo de cada shape.

    Private Enum PreviewMode
        FullCharacter = 0
        OnlyFace = 1
    End Enum

    Friend Enum GenderFilterMode
        Random = 0
        Male = 1
        Female = 2
    End Enum

    Private ReadOnly Property CurrentGenderFilter As GenderFilterMode
        Get
            If ComboBoxGender.InvokeRequired Then
                Return CType(ComboBoxGender.Invoke(Function() ComboBoxGender.SelectedIndex), GenderFilterMode)
            End If
            Return CType(Math.Max(0, ComboBoxGender.SelectedIndex), GenderFilterMode)
        End Get
    End Property

    Friend Enum MeshCandidateKind
        Skin = 0
        Outfit = 1
        HeadPart = 2
        ''' <summary>Robot/animal chunk montado por AttachPoint socket (NPC_.OBTE path,
        ''' ChunkOmodFormID>0, SlotMask=0). Bypasea slot conflict resolution (mount via
        ''' socket, no via armor slot) y NO debe forzar SkinTint (ShouldForceSkinTint).</summary>
        Attachment = 3
    End Enum

    Friend Class MeshCandidate
        Public DictKey As String = ""
        Public SlotMask As UInteger
        ''' <summary>The ARMA's OWN biped-slot footprint (EquipResolver.ArmaGeometryMask), WITHOUT the owning ARMO's
        ''' head-occlusion gate bits that <see cref="SlotMask"/> also carries. The SSE skin-ARMA BOD2-ownership
        ''' de-dup keys on THIS, so a Feet(37) skin candidate isn't credited slot 30 just because its ARMO
        ''' (SkinNaked) declares head-occlusion bits — otherwise childfeet's EyesChild (partition 30) survives the
        ''' drop. 0 for non-ARMA candidates (heads/chunks/attachments).</summary>
        Public ArmaOwnSlotMask As UInteger
        ''' <summary>BOD2 del ARMO dueño, crudo. SSE: es la máscara que el engine usa para el conflicto de
        ''' EQUIP entre ítems del outfit — `0x1403C462B` castea el ítem con `AsBipedObjectForm` (ARMO+0x1B0)
        ''' y compara con `SlotsOverlap 0x1401D2160` (any-bit) contra lo ya equipado; si solapa, no lo equipa.
        ''' También es la que alimenta `GetWornMask 0x14022B5A0` (OR de `[ARMO+0x1B8]`). NO confundir con
        ''' <see cref="ArmaOwnSlotMask"/> (los bits del armature, que gobiernan particiones) ni con
        ''' <see cref="SlotMask"/> (la mezcla de ambos). 0 para candidates sin ARMO.</summary>
        Public ArmoOwnSlotMask As UInteger
        ''' <summary>El ARMA declara una lista de intercambio de texturas de piel MASCULINA (NAM2) y esa
        ''' FLST tiene al menos una entrada. ⭐ Es el DESEMPATE del attach a igualdad de prioridad DNAM:
        ''' FO4 <c>0x140359A7E call 0x14045FDA0(ocupante, 0)</c> y SSE <c>0x140218D83 call 0x14027D200(ocupante, 0)</c>
        ''' leen <c>ARMA.skinTextureSwapLists[0]</c> (FO4 +0x1E0, SSE +0x140 — nombre del campo confirmado
        ''' con los símbolos de CommonLibSSE) y, si no es nulo, devuelven <c>forms.size()</c> por el getter
        ''' de dos instrucciones <c>mov eax,[rcx+0x30]; ret</c> (FO4 0x140589400, SSE 0x140320390; el 0x30
        ''' es el tamaño del BSTArray que arranca en BGSListForm+0x20). Con 0, el OCUPANTE conserva el slot.
        ''' <para>⛔ El índice es 0 = MASCULINO SIEMPRE, en los dos juegos (<c>xor edx,edx</c>), sin importar
        ''' el sexo del actor. No es una simplificación de la app: es lo que hace el motor.</para>
        ''' <para>Medido: 3 de 1065 ARMA de FO4 (las <c>AA_Synth_LArm_*</c>) y 5 de 1113 de SSE —y esas 5 son
        ''' las de PIEL: NakedTorso, NakedHands, NakedFeet, NakedTorsoArgonian, NakedFeetAfflicted—.</para></summary>
        Public ArmaTieneSwapDePielMasculina As Boolean
        Public Priority As Integer
        Public Kind As MeshCandidateKind
        Public SourceFormID As UInteger
        Public ArmorAddonFormID As UInteger
        Public MaterialSwapFormID As UInteger
        ''' <summary>Skyrim SE: the alternate textures of the model this candidate draws (EquipResolver.ResolverMalla, AlternateTextureLaw.Read); Nothing in Fallout 4.</summary>
        Public AlternateTextures As List(Of AlternateTextureLaw.Entry)
        Public ColorRemapIndex As Nullable(Of Single)
        ''' <summary>OBTS/OMOD resolution for this candidate. Applied AFTER the ARMA-direct
        ''' MaterialSwapFormID/ColorRemapIndex base, so DirectProperties and Properties of
        ''' IncludedOmods can stack/override. Populated by:
        '''   - CollectArmoCandidates (humanoid path): formType=ARMO, shared across addon shapes.
        '''   - CollectRobotCandidates (NPC_.OBTE path): formType=NPC_, shared across chunks of
        '''     the chosen combination. Each chunk gets its own MeshCandidate but they all link
        '''     back to the same OmodResolution so Properties apply once at the actor level.</summary>
        Public OmodResolution As ObjectTemplateResolver.CombinationResolution = Nothing
        ''' <summary>For chunk MeshCandidates emitted by the NPC robot path: the FormType context
        ''' the OmodResolutionApplier should use ("ARMO" for humanoid, "NPC_" for robot). Drives
        ''' which PropertyIndex enum interprets each Property idx. Defaults to "ARMO" because
        ''' the humanoid path is the legacy default.</summary>
        Public OmodResolutionFormType As String = "ARMO"
        ''' <summary>pre-S7 paso 7a, H-MSWP (propuesta §2.10.13, rv-64): the ACTOR's instance - the NPC's elected Object Template combination
        ''' (NpcMeshCollector.InstanciaDelActor), sealed on every piece of the actor's 3D when the candidate is armed: the skin, the worn
        ''' ARMA, the Object Template's pieces (the NPC's and a worn ARMO's). The reference's pass applies it AFTER the piece's own (the biped,
        ''' 0x14035A49E; then 0x14050BBC0 -&gt; 0x140255EC0, NpcMaterialResolver.ApplyShapeMaterialOverrides). Nothing for a head part (the FaceGen
        ''' head is hung after Load3D and nothing on its path calls the applier: 0x1402C8844 / 0x1402C8927, propuesta §2.10.13 «La cabeza FaceGen no la recibe»), for
        ''' a single piece (as the file) and for an actor without Object Template. Distinct from <see cref="OmodResolution"/>, the piece's
        ''' own instance (a worn ARMO's).</summary>
        Public ActorInstance As ObjectTemplateResolver.CombinationResolution = Nothing
        ''' <summary>pre-S7 F1-H0 / paso 4: the OMOD of an Object Template piece (an OMOD with a model, NpcMeshCollector.CollectOmodChunkCandidates);
        ''' 0 for any other candidate. The actor's tree hangs it (NpcMountingResolver.ColgarPorElArbolDelActor).</summary>
        Public ChunkOmodFormID As UInteger
        ''' <summary>Los slots que declara el ÍTEM del que cuelga este chunk (su BOD2), o 0 si no cuelga
        ''' de un ítem con slots — que es el caso de los chunks de robot y de criatura, que salen del
        ''' record del NPC y no de un ARMO.
        ''' <para>⛔ SÓLO para la categoría de display y el toggle. <see cref="SlotMask"/> se queda en 0 a
        ''' propósito: un attachment monta por SOCKET y NO está en la tabla de bipeds, así que no participa
        ''' del reparto de slots ni de la oclusión per-slot.</para>
        ''' <para>⛔ Y NO se deduce del hueso del socket, que sería una heurística con contraejemplo
        ''' medido: 16 NPC vanilla llevan CUERNOS DE BRAHMIN montados como chunk, y los cuernos cuelgan del
        ''' hueso de la cabeza. Por hueso, "Render headwear" les arrancaría los cuernos. El BOD2 del ítem
        ''' no se confunde: `Armor_MiningHelmet` (001240F1) declara {30,46}; los cuernos no vienen de
        ''' ningún ARMO.</para></summary>
        Public MountOwnerSlotMask As UInteger = 0UI
        ''' <summary>The Attach Point Index of the include that brought this OMOD (its byte +8, FO4 0x140251D90): the index the actor's tree
        ''' hangs the piece by (ConnectPointTreeLaw.Pieza: the child point's suffix when not 0, 0x14186F9D0, and the instance rename,
        ''' 0x14186F170).</summary>
        Public MountApIdx As Byte = 0
        ''' <summary>pre-S7 paso 7e (Q7d-2, user decision of 12-dic; re\paso4\re_armo_colgado.md §4 «Varios ARMA por ARMO»): the worn ARMA
        ''' whose pass hangs this piece of a worn ARMO - the biped hangs the ARMO's whole list once per ARMA that took the ARMO's instance (its
        ''' first slot shared with the ARMO, 0x140359A90..B15), with a new context and NEW CLONES each (0x14035A6C2 -&gt; 0x14035F550 per slot).
        ''' 0 = the first of them (the set the collector emits before the ARMA, as always); another ARMA's set is emitted from the whole
        ''' attach's table (NpcMeshCollector.InstanciasDelAttach, pre-S7 paso 7e rev7e-01) and names it. 0 for every other candidate.</summary>
        Public PasadaDeArmaFormID As UInteger = 0UI
        ''' <summary>pre-S7 paso 7e (Q7d-2; re\paso4\re_armo_colgado.md §3 punto 3): for a worn ARMA, the biped slot where it takes its ARMO's
        ''' instance - the first slot it WINS that its ARMO also covers (the writer's one-shot, 0x1403597E0: 0x140359A90..B15; the entry
        ''' NpcMeshCollector.EntradaDeLaInstancia finds), by the writer over the WHOLE attach - the skin, then every worn item
        ''' (NpcMeshCollector.InstanciasDelAttach, from the selection's table; rev7e-01); -1 when it holds none (then the biped hangs no piece
        ''' of the ARMO on it). The actor's tree reads it
        ''' (NpcMountingResolver.ColgarPorElArbolDelActor).</summary>
        Public RanuraDeLaInstancia As Integer = -1
        ''' <summary>The skin texture (TXST) this worn ARMA writes in the biped slots it takes (ArmoAddonLaw.PielDeRanura); 0 = none, and for the actor's own skin, which is the state's
        ''' (NpcMaterialResolver.ResolveActorSkinTextureSet: the live preview changes it without another attach).</summary>
        Public PielQueEscribe As UInteger = 0UI
        ''' <summary>The skin texture a GARMENT left in the slot this ARMA's model hangs from (NpcMeshCollector.InstanciasDelAttach, from the attach's table): the one of its SkinTint shapes. 0 = no
        ''' garment wrote one there: the actor's skin.</summary>
        Public PielDeSuRanura As UInteger = 0UI
        ''' <summary>Effective PartType: HDPT.PartType, falling back to the parent HNAM-chain
        ''' part type for sub-parts whose own PartType=0 (Misc). Used by skinning / FBNS
        ''' resolution / FaceTint candidacy where a Misc child of Face must behave Face-like.</summary>
        Public HeadPartType As Integer = -1
        ''' <summary>Raw PartType straight off the HDPT record (no HNAM-parent inheritance).
        ''' Used by ResolveTextureSet to gate the NPC.FTST fallback only to HDPTs that ARE
        ''' originally Face — Misc children that chain to Face via HNAM (MouthShadowFemale,
        ''' eye lashes/AO/wet) keep their authored material and don't inherit the head's
        ''' FTST diffuse (verified against Alijo vanilla CK bake).</summary>
        Public HeadPartTypeRaw As Integer = -1
        Public HeadPartColorFormID As UInteger
        Public TextureSetFormID As UInteger
        ''' <summary>HeadPart only: the HDPT record FormID this candidate was collected from.
        ''' Needed so the per-shape material pass can re-derive the ghoul head-rear bare-id gate
        ''' (FemaleHeadHumanRearTEMP 0x0004D0E9) without a separate lookup. 0 for non-HeadPart.</summary>
        Public HeadPartHdptFormID As UInteger
        ''' <summary>Gate del solid-tint por head part. CALCULADO sobre <see cref="HeadPartColorFormID"/>
        ''' (HDPT.CNAM), NO asignable: render y bake construyen el candidate en sitios distintos
        ''' (NpcMeshCollector.CollectHeadPartCandidate y FaceGenBuilder) y cada uno tenía su propia
        ''' definición — el render usaba el flag DATA 0x10 y el bake el CNAM. RENDER ≠ BAKE.
        ''' El gate MEDIDO es `CNAM &lt;&gt; 0`, NO el flag DATA 0x10 "Use Solid Tint": de las 5 HDPT con
        ''' CNAM&lt;&gt;0 en todo vanilla+DLC (pelo y hairline de Serana/Valerica) NINGUNA tiene el flag seteado
        ''' y el CK usó el CNAM igual — el corpus REFUTÓ el gate por flag. Ver la ley completa en
        ''' NpcMaterialResolver.ResolveHairTintColor y ResolveHeadPartSolidTintColor.
        ''' Al ser propiedad calculada la ley existe UNA SOLA VEZ y no puede volver a driftear.</summary>
        Public ReadOnly Property UseSolidTint As Boolean
            Get
                Return HeadPartColorFormID <> 0UI
            End Get
        End Property
        Public UsesBodyTexture As Boolean
        Public FaceGenTexturePrefix As String = ""
        Public Order As Integer
        ' From HDPT NAM0/NAM1 pairs (face head parts only, normally empty otherwise)
        Public RaceMorphTriPath As String = ""
        Public ChargenMorphTriPath As String = ""
        ' HDPT NAM0=1 "Tri" — the mesh's own morph tri (SkinnyMorph weight source). Its basename does NOT
        ' always match the mesh NIF (Hair08.nif → Elf\Male\ElfHair08.tri), so the record path is authoritative.
        Public MeshMorphTriPath As String = ""
        ''' <summary>Head-bake: dictKey del hermano <c>_faceBones.nif</c>. <c>DictKey</c> es el NIF PLANO —que es
        ''' el que se dibuja, igual que el motor— y esto queda como INSUMO para <see cref="HeadBakeService"/>.
        ''' Vacío fuera de FO4 / cuando no hay <c>_faceBones</c>.</summary>
        Public FaceBonesDictKey As String = ""
        ''' <summary>True = collect into candidates for logging/inspection but exclude from render.
        ''' Set for HDPT type=7 Meatcaps (inner-mouth geometry occluded by teeth; vanilla CK declares
        ''' them but normally not visible in static pose). Filtered out in SelectWinningCandidates.</summary>
        Public Hide As Boolean = False
        ''' <summary>HeadPart candidates only: True cuando un headwear aceptado oculta este head
        ''' part por la occlusion matrix vanilla (Hair ocluido por HairTop/HairLong/FaceGenHead;
        ''' FacialHair ocluido por FaceGenHead/Beard/Mouth; Eyebrows por FaceGenHead; HeadRear por
        ''' HairTop AND (HairLong OR FaceGenHead)). Se acepta con flag (no se descarta) para que
        ''' "Render headwear OFF" pueda destaparlo runtime.</summary>
        Public IsOccludedByHeadwear As Boolean = False
        ''' <summary>HeadPart candidates only: True cuando el candidato fue colectado via la
        ''' recursión HNAM de un parent (parentPartType≥0 en CollectHeadPartCandidate), no como
        ''' entry top-level de NPC.PNAM/RACE defaults. Vanilla engine renderiza HNAM-extras aunque
        ''' un headwear oculte al parent — sólo FaceGenHead full-face los tapa. Independiente del
        ''' raw type del extra: el flag de "entró via HNAM" es el que determina la regla de
        ''' addon, no su PartType. Contraejemplo: un hair cuya HNAM declara una hairline raw=3
        ''' (no Misc) — sin este flag cae en la rama Hair de occlusion y la gorra lo oculta.</summary>
        Public IsHnamExtra As Boolean = False
        ''' <summary>Hair candidates {30,31} only: qué particiones (Top=v30−v31, Long=v31−v30) se ZAPEAN
        ''' este render, según el modelo complementario main/hairline (ver <see cref="HairZapParts"/>).
        ''' MAIN bajo gorra [30] → Top; MAIN bajo casco [30,31] cae en IsOccludedByHeadwear (hide entero).
        ''' HAIRLINE bajo gorra [30] → Long (su top forehead queda); HAIRLINE bajo casco [30,31] → None
        ''' (under-helmet, entera visible). Mutuamente excluyente con IsOccludedByHeadwear (full-mask 32
        ''' u cobertura total del main). Plumbed a result.ShapeZapHairParts y consumido por
        ''' HairTopZapResolver (render) + ButtonSaveSceneNif_Click (export compacta los zapeados).</summary>
        Public ZapParts As HairZapParts = HairZapParts.None
    End Class

    Friend Class PreviewVariantDefinition
        Public RootNpcFormID As UInteger
        Public VariantId As Integer
        Public DisplayName As String = ""
        Public State As NPCVisualState
        Public UseFaceGen As Boolean
        ''' <summary>When True, <see cref="CollectMeshCandidates"/> skips Skin and Outfit
        ''' (only HeadParts enter the pipeline). Same mechanism the MainForm "Only Face"
        ''' PreviewMode triggers; the editor host sets this True for its renders.</summary>
        Public OnlyFaceCollect As Boolean = False
        ''' <summary>When True, <see cref="CollectMeshCandidates"/> collects ONLY the outfit (skips Skin,
        ''' HeadParts and robot chunks) — used by the Edit Outfit "selected piece only" preview.</summary>
        Public OnlyOutfitCollect As Boolean = False
        ''' <summary>Preview-only: collect THIS ARMA even if its race doesn't match the actor's
        ''' (<see cref="NpcRenderHost.RaceFilterBypassArmaFormID"/>). 0 = the engine rule applies to every ARMA.</summary>
        Public RaceFilterBypassArmaFormID As UInteger = 0UI
        Public ReadOnly Warnings As New List(Of String)
    End Class

    Friend Class TemplateDependencyEdge
        Public SourceFormID As UInteger
        Public DependentNpc As NPC_Data
        Public Categories As New List(Of String)
    End Class
    ''' <summary>Clasifica un BSSubIndexTriShape sub-segment según su userSlotID para determinar
    ''' si es geometría de "meatcap" — la cara interna del corte que sólo debe verse cuando la
    ''' parte del cuerpo fue severed. Vanilla FO4 oculta estas shapes hasta que el dismemberment
    ''' system las activa; en preview estático las ocultamos siempre, igual que HDPT type=7.
    ''' Rangos: 101..113 / 201..213 vienen del enum BSDismemberBodyPartType (nif.xml, certeza
    ''' estructural); 100/102/103 solo aparecen etiquetados "Gore" en el .xrc de BS-OS, por eso van
    ''' como Tentative y son removibles si aparece evidencia contraria.</summary>
    Public Enum MeatcapClassification
        ''' <summary>userSlotID = 0 (no slot) o cualquier valor fuera de los rangos de gore/cap.
        ''' Geometría visible normal del cuerpo/outfit/etc.</summary>
        Normal = 0
        ''' <summary>userSlotID ∈ {101..113, 201..213}. SECTIONCAP/TORSOCAP del enum oficial
        ''' BSDismemberBodyPartType. Identificación 100% spec del NIF.</summary>
        Confirmed = 1
        ''' <summary>userSlotID ∈ {100, 102, 103}. "Gore" según .xrc de BS-OS pero NO en el enum
        ''' NIF ni en docs de Bethesda. A confirmar con más NPCs / reverseo del motor.</summary>
        Tentative = 2
    End Enum

    ''' <summary>Categoría de un shape para los toggles diagnósticos de visibilidad. Calculada
    ''' al cargar el shape a partir del MeshCandidate.SlotMask + Kind. Los handlers de los
    ''' CheckBoxes setean RenderHide según esta categoría sin re-resolver candidates.</summary>
    Public Enum ShapeRenderCategory
        ''' <summary>Sin clasificar (accessories sin slot, etc). Siempre visible.</summary>
        Other = 0
        ''' <summary>Over-armor [A] puro: declara algún bit [A] (11-15) y NO toca BODY/[U].</summary>
        ArmorOver = 1
        ''' <summary>Underarmor outfit: Kind=Outfit con BODY (bit 3) o [U] (bits 6-10). Ropa que
        ''' va debajo del armor (AAClothesCait, fatigues, etc.). Controlado por "Render underarmor".</summary>
        Underarmor = 2
        ''' <summary>Naked hands: Kind=Skin con bits hand (4/5) sin BODY. Piel de manos desnudas.
        ''' Se oculta junto con el resto del body skin via "Render body".</summary>
        NakedHands = 3
        ''' <summary>Glove de outfit: Kind=Outfit con bits hand (4/5) y sin BODY/[U]. Independiente
        ''' del cuerpo desnudo — sigue las reglas de outfit, no se toggle como body.</summary>
        GloveOutfit = 4
        ''' <summary>Head part (Kind=HeadPart). Forma parte del NPC desnudo — controlado por "Render body".</summary>
        HeadPart = 5
        ''' <summary>Body skin: Kind=Skin con bit BODY (3). Cuerpo desnudo del NPC (torso+piernas+pies
        ''' en FO4 vanilla — no hay slot feet). Controlado por "Render body".</summary>
        BodySkin = 6
        ''' <summary>Headwear: Kind=Outfit con bits exclusivos de cabeza/cara (HairTop/HairLong/
        ''' FaceGenHead/Headband/Eyes/Beard/Mouth) y SIN tocar BODY/[U]/[A]/hand. Helmets, caps,
        ''' glasses, bandanas, masks. Controlado por "Render headwear".</summary>
        Headwear = 7
    End Enum

    Friend Class PreviewResolutionResult
        Public ReadOnly Shapes As New List(Of IRenderableShape)
        ''' <summary>pre-S7 paso 7a (rev7a-04): the actor's instance this render sealed on its candidates (NpcMeshCollector.InstanciaDelActor;
        ''' Nothing = none). The skin's fast path reads it from the host's LastRenderData: it does not build it again (no draw of the session's
        ''' generator from a gesture that is not a draw, and the same instance as the full render).</summary>
        Public InstanciaDelActor As ObjectTemplateResolver.CombinationResolution
        ''' <summary>Every NIF the collector loaded for the preview, also one that gives no shape (S5 X16: the preview lists the shapes
        ''' its loader leaves out - RenderRequest.SourceNifs -, as with the pieces that do give shapes).</summary>
        Public ReadOnly SourceNifs As New List(Of Nifcontent_Class_Manolo)
        ''' <summary>S5 F2.1: each drawn head part's position in its list, by HDPT FormID (NpcMeshCollector.HeadPartPositionsOf), read by the
        ''' writer of IRenderableShape.ActorAssembly (NpcRenderHost.ApplyRenderToggleVisibility).</summary>
        Public ReadOnly HeadPartPositions As New Dictionary(Of UInteger, Integer)
        Public SkeletonKey As String = ""
        Public ReadOnly Warnings As New List(Of String)
        ''' <summary>Shape reference -> mesh dictionary key path (for TRI file lookup).</summary>
        Public ReadOnly MeshDictKeys As New Dictionary(Of IRenderableShape, String)
        ''' <summary>Camino head-bake (gate ON): shape del NIF PLANO -> dictKey de su hermano
        ''' <c>_faceBones.nif</c>, que es el INSUMO del cálculo (nunca se dibuja, igual que en el motor).
        ''' Vacío con el gate OFF. Lo consume <c>BuildRenderPlan</c> para armar el <see cref="HeadBakeService"/>.</summary>
        Public ReadOnly ShapeFaceBonesKeys As New Dictionary(Of IRenderableShape, String)
        ''' <summary>Shape reference -> chargen morph TRI path (from HDPT NAM0=2/NAM1).</summary>
        Public ReadOnly ShapeChargenTriPaths As New Dictionary(Of IRenderableShape, String)
        ''' <summary>Shape reference -> race morph TRI path (from HDPT NAM0=0/NAM1, expression file).</summary>
        Public ReadOnly ShapeRaceMorphTriPaths As New Dictionary(Of IRenderableShape, String)
        ''' <summary>Shape reference -> mesh morph TRI path (from HDPT NAM0=1/NAM1). SkinnyMorph weight source;
        ''' basename may differ from the mesh NIF, so this is the authoritative path (vs ChangeExtension guess).</summary>
        Public ReadOnly ShapeMeshMorphTriPaths As New Dictionary(Of IRenderableShape, String)
        ''' <summary>pre-S7 paso 11 (F1-H4): the actor's biped pieces for FO4_Base_Library.BipedScaleTargets (NpcMeshCollector.PiezasDelBiped:
        ''' the skin's drawn ARMA, then the worn ARMO in the inventory's order with all their ARMA); empty in Skyrim. Replaces the per-shape
        ''' sculpt source of the old [U] / [A] rule (ShapeArmaSculpt / ShapeArmaFormID).</summary>
        Public ReadOnly PiezasDelBiped As New List(Of BipedScaleTargets.PiezaPuesta)
        ''' <summary>pre-S7 paso 11: each shape's index in <see cref="PiezasDelBiped"/>; -1 (or absent) = the head parts and all that is not a
        ''' biped entry (weight only, never NNAM or sculpt).</summary>
        Public ReadOnly ShapePieza As New Dictionary(Of IRenderableShape, Integer)
        ''' <summary>Per-shape categoría para toggles diagnósticos de visibilidad. Ver
        ''' ApplyRenderToggleVisibility.</summary>
        Public ReadOnly ShapeCategory As New Dictionary(Of IRenderableShape, ShapeRenderCategory)
        ''' <summary>Per-shape: True cuando el shape proviene de un HeadPart ocluido por algún
        ''' headwear aceptado (occlusion matrix vanilla — pelo bajo casco, etc.). Usado por
        ''' ApplyRenderToggleVisibility: con "Render headwear" ON el head part ocluido se oculta;
        ''' OFF lo destapa para mostrar el pelo/barba/etc bajo el headwear oculto.</summary>
        Public ReadOnly ShapeOccludedByHeadwear As New Dictionary(Of IRenderableShape, Boolean)
        ''' <summary>Per-shape: the OWN worn biped-slot mask of the candidate this shape came from
        ''' (bit N-30 = biped slot N).
        ''' Stored only for worn-item (Kind=Outfit) shapes; head parts / skin have no entry (own slots = 0).
        ''' ApplyRenderToggleVisibility rebuilds the per-segment occlusion mask (IRenderableShape.CoveredSlotsMask)
        ''' from these every apply, scoped to the items CURRENTLY rendered — so a render toggle that hides an
        ''' item (e.g. Pipboy under "Render armor" OFF) drops its slots from the occluding set and the segments
        ''' it covered re-appear. NOT a static covered mask: covered-by-OTHERS is recomputed at toggle time
        ''' (ORDER / other-items rule). ⛔ El self-exclude ya NO sale de excluir el propio grupo: sale de
        ''' la tabla de dueños por model path (NpcMeshCollector.TablaDeDuenosPorSlot).</summary>
        Public ReadOnly ShapeOwnSlots As New Dictionary(Of IRenderableShape, UInteger)
        ''' <summary>Per-shape BOD2 del ARMATURE (ARMA) dueño, sin los bits que sólo declara el ARMO. SSE:
        ''' es la máscara que gobierna qué particiones de cabeza oculta el ítem del slot de pelo — el writer
        ''' de la tabla del biped (0x140218DB0) guarda el ARMA en `entry+0x18` recorriendo los bits del ARMA,
        ''' y la fase 2 de 0x14021DAE0 agrupa por ese puntero. Ver NpcMeshCollector.HeadPartHideMask.</summary>
        Public ReadOnly ShapeArmaOwnSlots As New Dictionary(Of IRenderableShape, UInteger)
        ''' <summary>Per-shape BOD2 del ARMO dueño, CRUDO. Hace falta junto con <see cref="ShapeArmaOwnSlots"/>
        ''' para reproducir el one-shot del writer del attach: <c>0x1403597E0</c> barre los slots ascendente
        ''' y escribe el descriptor del ARMO en <c>table[slot]+0x10</c> UNA sola vez
        ''' (<c>0x1403599CA xor bl,bl</c> / <c>0x140359AAB call [ARMO+0x1E0 vt+0x38]</c> /
        ''' <c>0x140359B15 mov bl,1</c>), en el PRIMER slot que el ARMA ganó y el ARMO también declara; en
        ''' los demás queda el ARMA. De ahí sale el estado del slot occluder que lee <c>0x14035E473</c>.
        ''' Ver NpcMeshCollector.OccluderConDispositivo.</summary>
        Public ReadOnly ShapeArmoOwnSlots As New Dictionary(Of IRenderableShape, UInteger)
        ''' <summary>Per-shape: ver <c>MeshCandidate.ArmaTieneSwapDePielMasculina</c>. Lo consume el
        ''' desempate de NpcMeshCollector.TablaDeDuenosPorSlot.</summary>
        Public ReadOnly ShapeArmaSwapDePiel As New Dictionary(Of IRenderableShape, Boolean)
        ''' <summary>Per-shape: FormID del ARMA dueña. ⛔ NO confundir con la fuente de sculpt de antes (pre-S7 paso 11: ShapePieza). Éste es la IDENTIDAD del armature, y la necesita el desalojo del
        ''' primer loop del writer, que compara punteros de <c>TESModel</c> — o sea objetos, no paths.</summary>
        Public ReadOnly ShapeArmaAddonFormID As New Dictionary(Of IRenderableShape, UInteger)
        ''' <summary>Per-shape: FormID del ARMO dueño (<c>candidate.SourceFormID</c>). Lo necesita el
        ''' primer loop del writer para saltear a las ARMA HERMANAS del mismo ARMO
        ''' (<c>0x1403598D8</c> + <c>0x1403598E1</c>). ⛔ NO es la fuente de sculpt (pre-S7 paso 11: ShapePieza).</summary>
        Public ReadOnly ShapeArmoFormID As New Dictionary(Of IRenderableShape, UInteger)
        ''' <summary>Per-shape: el <see cref="MeshCandidateKind"/> del candidato del que salió.
        ''' <para>⛔ NO es <see cref="ShapeCategory"/>. Ésa es la clasificación DE LA APP para los toggles
        ''' de render y se decide por los bits del slot, así que manda a <c>Other</c> tanto a una PIEL que
        ''' no declare cuerpo ni manos como a un ATTACHMENT que no declara nada. Las dos decisiones que
        ''' consumen esto son del motor y no de la UI: quién se adjunta al biped (la piel, siempre) y
        ''' quién NO está en la tabla y por lo tanto no tiene oclusión per-slot (los attachments, que
        ''' montan por socket).</para></summary>
        Public ReadOnly ShapeKind As New Dictionary(Of IRenderableShape, MeshCandidateKind)
        ''' <summary>Per-shape DNAM priority (Male/Female, gender-resuelto) del ARMA dueño. SSE: en empate de
        ''' biped-slot decide qué ítem lo POSEE para la oclusión per-partición (fase 1 de 0x14021DAE0 — el
        ''' owner de cada slot en `entry+0x18`). Seteado para worn items (Kind=Outfit) Y para la PIEL
        ''' (Kind=Skin), igual que ShapeArmaOwnSlots: en el motor el ARMA de la piel se adjunta como
        ''' cualquier otra y también gana slots. Ver NpcRenderHost.ApplyRenderToggleVisibility (mapa de
        ''' dueños por-slot SSE, pase 0).</summary>
        Public ReadOnly ShapePriority As New Dictionary(Of IRenderableShape, Integer)
        ''' <summary>Per-shape occlusion group id (uno por candidate; todas sus shapes comparten el mismo).
        ''' ⛔ YA NO ES el mecanismo de "un ítem nunca se ocluye a sí mismo": esa rama —el OR de los OTROS
        ''' grupos— se fue cuando la oclusión pasó a resolverse por DUEÑO DE SLOT (identidad de model path,
        ''' NpcMeshCollector.TablaDeDuenosPorSlot), donde el self-exclude sale por construcción. Hoy este id
        ''' sólo sirve como clave para deduplicar el aporte de un candidate a `groupSlots`, o sea a
        ''' `occupiedVisible`, que es el análogo de la máscara worn del motor.</summary>
        Public ReadOnly ShapeSlotGroup As New Dictionary(Of IRenderableShape, Integer)
        ''' <summary>The biped slot THIS NPC's race reserves for the Pipboy, as a slot-30-relative bit mask,
        ''' from RACE.DATA 'Pipboy Biped Object' via
        ''' <see cref="RaceUtil.RacePipboyMask"/>. Es dato POR RAZA, no la constante 60. Lo consume el
        ''' `occluderSlotBit` de la oclusión per-segmento; ⛔ ya NO hay ningún strip que lo use (el motor no
        ''' saca ese bit de la máscara worn — ver NpcRenderHost).
        ''' 0 when the race declares None, and always 0 on Skyrim (no such field; slot 60 is generic there).</summary>
        Public PipboySlotMask As UInteger = 0UI
        ''' <summary>Monotonic seed for <see cref="ShapeSlotGroup"/> ids. LoadNifShapes runs once per
        ''' candidate; it claims one id per call via the post-increment below.</summary>
        Public OcclusionGroupSeq As Integer = 0
        ' ⛔ ACA VIVIA `HeadOcclusionMask`, la UNION plana de los tres canales (A|B|B+1|C) que el render le
        ' aplicaba igual a todo head-part. Se borro, no se dejo al lado del modelo nuevo: el motor NO aplica
        ' una union —el driver 0x140506460 recorre los canales por separado y cada uno va a un TIPO distinto
        ' de head-part— asi que la union era una segunda ley compitiendo con la de verdad. Hoy la mascara
        ' per-segmento sale de NpcMeshCollector.HeadPartChannelMask (FO4) y de HeadPartHideMask (SSE), y el
        ' whole-hide del face-cull A lo resuelve SelectWinningCandidates. Un campo que ya nadie lee pero
        ' sigue actualizandose es exactamente el carril paralelo que se desincroniza.
        ''' <summary>A: face-cull biped object [race+0x12C] (RACE DATA+0x44, engine master SSE 0x1403C2940). Si el
        ''' worn set cubre este slot ⇒ whole-node cull de la cabeza (`or [headNode+0xF4],1`) — cascadea a TODO
        ''' head-part. NO es per-partición, así que NO forma parte de la máscara CoveredSlotsMask del render.</summary>
        Public HeadFaceCullMask As UInteger = 0UI
        ''' <summary>B: hair biped object [race+0x130] (RACE DATA+0x48, engine SSE 0x1403C2940 / attach SSE 0x14021DAE0
        ''' fase 2). Es el slot de pelo (bit único en SSE). El ítem que ocupa este slot oculta, en el subárbol
        ''' de la cabeza, las particiones de TODO su BOD2 (ver NpcMeshCollector.HeadPartHideMask). Se combina
        ''' render-time con los BOD2 de los ítems renderizados para producir la máscara per-partición.</summary>
        Public HeadHairSlotMask As UInteger = 0UI
        ''' <summary>B y B+1 POR SEPARADO. <see cref="HeadHairSlotMask"/> es la UNIÓN de los dos y no
        ''' alcanza donde la ley distingue cuál es cuál: el motor hace dos llamadas con tags distintos
        ''' (0x140506733 con B, 0x1405067A3 con B+1) y el recorte de las particiones del pelo es por slot.
        ''' ⛔ Con B = −1 el primero vale 0 y el SEGUNDO es el bit del slot 30 —el motor calcula B+1 sin
        ''' guard, 0x14050677B/0x140506782/0x140506789—; la sede de eso es RaceUtil.RaceHairSecondBit.</summary>
        Public HeadHairFirstBit As UInteger = 0UI
        Public HeadHairSecondBit As UInteger = 0UI
        ''' <summary>C: facial-hair biped object (FO4 <c>RACE.DATA+0x40</c> "Beard Biped Object" →
        ''' <c>race+0x1B8</c>, motor 0x140506460). Canal PROPIO: el motor lo aplica per-segmento SÓLO sobre el
        ''' head-part de tipo 4 y sus extra parts, nunca sobre el pelo. Skyrim no declara el campo ⇒ 0.
        ''' Ver <see cref="NpcMeshCollector.HeadPartChannelMask"/>, que es donde vive el mapeo tipo→canal.</summary>
        Public HeadFacialHairMask As UInteger = 0UI
        ''' <summary>Per-shape: el PartType EFECTIVO del head-part que produjo la shape (el mismo
        ''' <c>MeshCandidate.HeadPartType</c>, con herencia HNAM del padre). El motor elige a qué canal de
        ''' oclusión pertenece un head-part POR TIPO —tipo 3 al canal de pelo, tipo 4 al de vello facial— y
        ''' arrastra a sus extra parts con el tipo del padre, que es exactamente lo que modela el tipo
        ''' efectivo. Ausente = no es head-part. Consumido por NpcRenderHost para pedirle a
        ''' <see cref="NpcMeshCollector.HeadPartChannelMask"/> la máscara de ESTE canal.</summary>
        Public ReadOnly ShapeHeadPartType As New Dictionary(Of IRenderableShape, Integer)
        ''' <summary>Per-shape: qué particiones de un Hair {30,31} se ZAPEAN este render (Top=v30−v31,
        ''' Long=v31−v30), según el modelo complementario main/hairline (ver <see cref="HairZapParts"/>).
        ''' A diferencia de ShapeOccludedByHeadwear (oculta la mesh entera), esto zapea SÓLO los vértices
        ''' de la(s) partición(es) indicada(s). Consumido por HairTopZapResolver (emite un canal de zap
        ''' con la unión de los vertex-sets) y por ButtonSaveSceneNif_Click (compacta los vértices
        ''' zapeados al exportar, agnóstico a la partición). Gated por "Render headwear": OFF descarta el
        ''' zap (BuildCompositeMorphResolver no engancha el resolver) y la mesh se destapa entera, igual
        ''' que el resto de la oclusión. Shapes ausentes / con valor None no tienen zap.</summary>
        Public ReadOnly ShapeZapHairParts As New Dictionary(Of IRenderableShape, HairZapParts)
        ''' <summary>Per-shape: clasificación de meatcap. Confirmed (enum NIF SECTIONCAP/TORSOCAP)
        ''' o Tentative (BS-OS-only, userSlotID 100/102/103) → la shape es geometría interna del
        ''' corte que sólo se ve post-dismemberment. ApplyRenderToggleVisibility la oculta por
        ''' default (igual que HDPT type=7 Meatcaps, que ya se filtran en SelectWinningCandidates).
        ''' Shapes ausentes del dict o con valor Normal son geometría visible regular.</summary>
        Public ReadOnly ShapeMeatcap As New Dictionary(Of IRenderableShape, MeatcapClassification)
        ''' <summary>Per-shape: True iff the shape's owning candidate had UsesBodyTexture=True
        ''' (HDPT.DATA flag 0x40, post CBBE-style override fix). Lets the fast-path
        ''' (RefreshBodySkinLivePreview) know which HeadPart shapes pull their diffuse from the
        ''' actor's body skin TXST and therefore need a re-resolve when state.SkinFormID changes.
        ''' Without this, ghoul/synth/etc. NPCs whose CBBE override forced UsesBodyTexture=True
        ''' would render the OLD body diffuse on the headRear after a WNAM combo change.</summary>
        Public ReadOnly ShapeUsesBodyTexture As New Dictionary(Of IRenderableShape, Boolean)
        ''' <summary>Per-candidate NIF — populated by LoadNifShapes for the Object Template's pieces, the worn ARMA models their ARMO's
        ''' pieces hang on (pre-S7 paso 4) and the Pip-Boy: the exact instance (multi-instance robot chunks: 3 arm candidates share DictKey
        ''' but each parses its own fresh NIF). Reference equality is intentional.</summary>
        Public ReadOnly CandidateNif As New Dictionary(Of MeshCandidate, Nifcontent_Class_Manolo)
        ''' <summary>Per-shape → owning MeshCandidate. Populated by LoadNifShapes at NIF-load
        ''' time. Used by paths that mutate material state per-shape but only have access to the
        ''' shape (e.g. RefreshFaceTintLivePreview, where the user-facing edit refreshes color
        ''' uniforms on every mesh and needs candidate.HeadPartType to gate hair color
        ''' resolution correctly per shape). Without this dict the live-edit path was forced to
        ''' iterate model.meshes blindly and apply hair color to any palette-enabled material —
        ''' which leaked hair color into robot armor / face / body shapes with palette opt-in.</summary>
        Public ReadOnly ShapeCandidate As New Dictionary(Of IRenderableShape, MeshCandidate)
        ''' <summary>Plan de mount: los (boneName, desiredWorld) del árbol del actor (NpcMountingResolver.ColgarPorElArbolDelActor, pre-S7
        ''' F1-H0: el reposo del juego de cada hueso que el árbol pone distinto del rig). El aplicador (NpcMountingResolver.ApplyMountPlanForActor)
        ''' escribe la capa <c>MountDeltaTransform</c> de cada hueso padre primero. La animación HKX no pelea con el mount: el Δ se computa
        ''' contra el clipBase medido del clip (HkxPoseImportSession).</summary>
        Public ReadOnly MountDesiredWorlds As New List(Of MountDesiredWorldEntry)
        ''' <summary>pre-S7 F1-H0 / paso 4 (propuesta_pre_s7.md §2.10.1): the shapes of the Object Template's pieces, the NPC's and its worn
        ''' ARMO's, which the actor's tree handles (NpcMountingResolver.ColgarPorElArbolDelActor, ConnectPointTreeLaw); empty without pieces.
        ''' PlumbNoAnimSyncMasks takes their No Anim Sync from <see cref="NoAnimSyncDelArbol"/>.</summary>
        Public ReadOnly FormasDelArbol As New HashSet(Of IRenderableShape)
        ''' <summary>The No Anim Sync of each bone of the actor's tree (the bits 16-19 of the node that binds it, FO4 0x1413998F0), by the app's
        ''' key; Nothing without the tree.</summary>
        Public NoAnimSyncDelArbol As Dictionary(Of String, Byte)
    End Class

    ''' <summary>Entry del plan de mount: el mundo de reposo del juego que el árbol del actor da a un bone.
    ''' <para><c>TargetSkel</c> ata el entry a la SkeletonInstance contra la que se computó (per-ARMA
    ''' clones no reciben entries del base por bone-name collision).</para></summary>
    Public Class MountDesiredWorldEntry
        Public BoneName As String
        Public DesiredWorld As Transform_Class
        Public ContextLabel As String
        Public TargetSkel As SkeletonInstance
    End Class
    Friend Class TraitsState
        ''' <summary>FormID of the NPC_ record this Traits bucket was resolved FROM — own FormID for a
        ''' non-inheriting NPC, or the terminal template source when Use Traits walked the chain. Lets
        ''' the face appearance reads (tint/morphs) pull from the inherited source, mirroring how
        ''' HeadPartFormIDs already travel in this state. Propagated to NPCVisualState.TraitsSourceFormID.</summary>
        Public SourceFormID As UInteger
        Public IsFemale As Boolean
        ''' <summary>pre-S7 paso 5 (rv-73): ACBS Configuration Flags bit 19 of the same traits NPC_ (Fallout 4 «Swap Gender Anims», Skyrim SE
        ''' «Opposite Gender Anims»): it inverts bit 0 for the animation sex (FO4 0x140C59394..A5 in 0x140C5D950; SSE 0x1406B6600).</summary>
        Public AnimacionesDelOtroSexo As Boolean
        Public RaceFormID As UInteger
        Public SkinFormID As UInteger
        ''' <summary>Raw NPC.MWGT slots — Nothing means the slot was the engine "Default" sentinel
        ''' (Single.MaxValue). Only the body-weight resolver should consume these; everywhere else
        ''' should read NPCVisualState.WeightX after ApplyRaceFallbacks materializes them.</summary>
        Public WeightThin As Single?
        Public WeightMuscular As Single?
        Public WeightFat As Single?
        ' [TEST: TPLT-traits-bucket] Face-appearance fields live in the Traits bucket: the template
        ' flags total 15 bits but don't pin each NPC_ subrecord to a specific bit, so these ride
        ' "Use Traits" — the CK Traits tab covers the actor's visual identity (race, skin, head, hair),
        ' same conceptual bucket as RNAM/WNAM/MWGT.
        Public HeadTextureFormID As UInteger
        Public HairColorFormID As UInteger
        Public FacialHairColorFormID As UInteger
        Public HasTextureLighting As Boolean
        Public TextureLightingColor As Color = Color.Empty
        Public HeadPartFormIDs As New List(Of UInteger)
        ' [TEST: TPLT-traits-bucket] NPC ObjectTemplate (OBTE/OBTS) rides "Use Traits" (bit0), NOT
        ' "Use Model/Animation" (bit6): GutsyTemplateProbe over all 4365 load-order NPC_ shows ZERO
        ' inherit OBTS via bit6; the rank variants (encMrGutsy02/03/04, SentryBot/Assaultron/Synth
        ' encounters) reach the OBTS holder ONLY via bit0 — 225 NPCs go from empty→rendered, 0
        ' regressions. Matches the CK, where "Object Template" lives on the Traits tab.
        ''' <summary>Full OBTE/OBTS combinations — used by the robot-chunk path resolver.</summary>
        Public ObjectTemplateCombinations As New List(Of FO4_Base_Library.Canon.IBloque_Combinations)
        ''' <summary>True when source NPC_ had an OBTE present.</summary>
        Public HasObjectTemplate As Boolean = False
        ''' <summary>NPC.APPR (Attach Parent Slots) — list of AP keywords the actor exposes
        ''' as the initial pool for OBTE OMOD AP-filter. Brahmin: [ap_HornsL, ap_HornsR, ap_PackBase];
        ''' Codsworth: presumed empty/different — AP filter only applies when NPC.APPR != empty.</summary>
        Public AttachParentSlotFormIDs As New List(Of UInteger)
    End Class

    Friend Class InventoryState
        ''' <summary>⛔ El NPC del que salio este inventario: el terminal de la cadena de Inventory, o el propio.
        ''' Es lo que ancla la hoja de LVLN entre resoluciones, igual que `TraitsState.SourceFormID`.</summary>
        Public SourceFormID As UInteger
        Public DefaultOutfitFormID As UInteger
        Public SleepOutfitFormID As UInteger
    End Class

    Friend Class NPCVisualState
        Public FormID As UInteger
        Public RootNpcFormID As UInteger
        Public TraitsSourceFormID As UInteger
        Public InventorySourceFormID As UInteger
        Public ModelSourceFormID As UInteger
        Public VariantLabel As String = ""
        Public IsFemale As Boolean
        ''' <summary>pre-S7 paso 8 (F1-H5, «en vivo», P-H4 of 4-dic): the Height Min / Max the body editor has on its sliders and has not
        ''' written yet (EditBody_Form.AlturaQueQuedaria; Nothing = that slider unchanged). Only the editor host's states carry it; the view's
        ''' height reads it over the session's override and the drawn base (NpcMorphPoseResolver.AlturaDelActor).</summary>
        Public AlturaDelEditorMin As Single?
        Public AlturaDelEditorMax As Single?
        ''' <summary>pre-S7 paso 5: the traits NPC_'s bit 19 (<see cref="TraitsState.AnimacionesDelOtroSexo"/>), with its race and bit 0.</summary>
        Public AnimacionesDelOtroSexo As Boolean
        ''' <summary>pre-S7 paso 5 (5.3, rev-05): the KWDA of the drawn NPC_ after its template chain (the materialized shadow, Use Keywords), read by
        ''' the subgraph election and the IDLE conditions (0x140C592C0: the NPC's keywords, 0x1404FDDE0).</summary>
        Public PalabrasClave As New List(Of UInteger)
        Public RaceFormID As UInteger
        Public SkinFormID As UInteger
        Public DefaultOutfitFormID As UInteger
        Public SleepOutfitFormID As UInteger
        Public HeadTextureFormID As UInteger
        ' FTST PROPIO del NPC (NPC_.FTST), capturado ANTES del fallback DFTM que pisa HeadTextureFormID en
        ' BuildNPCVisualState. Distingue "el NPC declara su cara" (FTST) del default de raza (DFTM), para la
        ' precedencia FTST > HDPT.TNAM > DFTM en ResolveTextureSet. 0 = el NPC no tiene FTST propio.
        Public ExplicitHeadTextureFormID As UInteger
        ''' <summary>FO4 SÓLO. ACBS\Flags bit 0x01000000 "Diffuse Alpha Test" del
        ''' NPC. Es el ÁRBITRO record-driven del alpha de la cabeza: el CK fabrica el NiAlphaProperty (0x2EC) sii
        ''' este flag (RE CreationKit 0x140ED9BD6 → gate [npc+0x9b]&1 = bit 24 de ACBS). Reemplaza el proxy
        ''' isNpcExplicitFaceTextureSet, que fallaba para Valentine (su material con alpha viene por MSWP, no por
        ''' el TXST del FTST, así que el FormID no coincidía) y daba falso-positivo si el RACE.DFTM apuntaba a un
        ''' material con alpha (DiMA: DFTM=SkinHeadValentine con alpha, PERO sin este flag ⇒ sólido, como el CK).
        ''' Gobierna render (HasAlphaTest), bake (WriteAlphaPropertyToShape) y el compositor del _d. Ver
        ''' 40-bake-leyes-fo4. SSE: bit 24 = "Unknown 24" (sin uso) ⇒ siempre False.</summary>
        Public HeadDiffuseAlphaTest As Boolean
        Public HairColorFormID As UInteger
        ''' <summary>SSE-ONLY RaceMenu absolute hair tint (packed 0xRRGGBB) from an applied .jslot's actor.hairColor.
        ''' When set it takes precedence over <see cref="HairColorFormID"/> (the CLFM) at hair-material resolution
        ''' (ResolveHairTintColor), matching skee's ApplyMappedPreset. Nothing = fall back to the CLFM. SSE-only.</summary>
        Public SseHairColorRgb As Integer?
        Public FacialHairColorFormID As UInteger
        Public HasTextureLighting As Boolean
        ''' <summary>QNAM RGBA. Alpha is the body SoftLight intensity (vanilla = 1.0 by convention,
        ''' synced with the slot-12 SkinTone tint layer's Value). When the editor mutates slot-12
        ''' Value or Color, ResolveNpcSkinToneColor packs the new (Color, Value/100) back here so
        ''' face and body stay symmetric — the engine itself reads QNAM.A as the body softlight
        ''' opacity (QNAM 'Texture lighting' is an RGBA float struct), so this
        ''' preserves engine-fidelity while reflecting the user's edit.</summary>
        Public TextureLightingColor As Color = Color.Empty
        ''' <summary>Ajuste manual del skin tone del CUERPO autorado en Edit Body (overlay -> state). YA ESTA
        ''' APLICADO dentro de <see cref="TextureLightingColor"/>; se guarda ademas crudo porque el refresh en
        ''' vivo re-resuelve el tono desde el record y necesita volver a sumarlo. NUNCA se aplica a la resolucion
        ''' que consume la CARA (ResolveNpcSkinToneColor): el punto de la feature es que el origen del match no
        ''' se mueva. Nothing = sin ajuste.</summary>
        Public SkinToneOffset As SkinToneQnamOffset = Nothing
        Public HeadPartFormIDs As New List(Of UInteger)
        Public LoadoutArmorFormIDs As New List(Of UInteger)
        ''' <summary>pre-S7 paso 6 (rev6-13; rv-66, pre_s7\propuesta_pre_s7.md:603; rev6-36): per worn ARMO that came through LVLI of the
        ''' outfit, the context of ITS RESULT of the leveled-list law (LeveledListLaw.Calcular: the innermost roll's level or the epic one, the
        ''' epic flag, the LLKC pairs in the engine's order, 0x140316CD0) - what the alta 0x140504040 hands to 0x140502C70 (0x140504419..445).
        ''' Written by VestirParaRender from the outfit's realization; read by ObjectTemplateSelectorLaw as that ARMO's context. Equal in the
        ''' render and the bake (not in DebenDiferirEntreRenderYBake).
        ''' <para>pre-S7 paso 7d (rev6-13, rv-66): THE ONE OWNER of a worn ARMO's context - LoadoutArmorContextKeywords and
        ''' OutfitArmorPick.ContextKeywords (the sampled keywords of the transition) are gone; the AddonIndex reads the instance the selector
        ''' elects with this context (ArmoAddonLaw.PedidoAddon).</para></summary>
        Public ContextoLlkcDeRopa As New Dictionary(Of UInteger, ObjectTemplateSelectorLaw.Contexto)
        ''' <summary>pre-S7 paso 6 (rv-84): the election of the NPC's Object Template combination and its «Don't Use All» members
        ''' (ObjectTemplateSelectorLaw), Nothing without one. A gesture that is not a draw anchors it from the published state.</summary>
        Public ObjectTemplateEleccion As ObjectTemplateSelectorLaw.Eleccion
        ''' <summary>pre-S7 paso 6: the selector's context the election was made with (immutable; the level filters the list's members,
        ''' 0x140252070..07F, when the pieces are built from the election).</summary>
        Public ObjectTemplateContexto As ObjectTemplateSelectorLaw.Contexto = ObjectTemplateSelectorLaw.Contexto.Vacio
        ''' <summary>pre-S7 paso 6 §3q (rev6-20; user decision of 9-dic, pre_s7\decisiones_usuario.md:145): True when
        ''' <see cref="ObjectTemplateContexto"/> came from the roll of a section-2 gesture (the list's path), kept by the repaints of that
        ''' view; a click on the NPC in section 1 drops it (NpcStateResolver.LeveledLeafPin.DelClicEnLaSeccion1). The bake's state leaves it
        ''' False (it is not one of the elections the bake copies, and nothing in the bake reads it); G16 anchors its render to the bake's.</summary>
        Public ContextoDelGestoDeLista As Boolean
        ''' <summary>pre-S7 paso 6 (rv-84, P-ROPA / P-CASCO): per worn ARMO with an Object Template, its election.</summary>
        Public EleccionesDeRopa As New Dictionary(Of UInteger, ObjectTemplateSelectorLaw.Eleccion)
        ''' <summary>pre-S7 paso 6 (P-NIVEL, rv-84): the «List level» this state was resolved with (the leaf anchors are tested against
        ''' HojasPosibles of that level).</summary>
        Public NivelDeLista As Integer = 1
        ''' <summary>pre-S7 paso 6b (6.0.2 (a), P6-5; rev6-09): the leaf of each slot whose chain asks a leveled list, slot (0..12) -> (list,
        ''' leaf), as the 13-slot roll left it (NpcStateResolver.SortearRanuras; with «Calc For Each Template» one per slot). A gesture that
        ''' is not a draw anchors them per slot. Equal in the render and the bake.</summary>
        Public HojasPorRanura As New Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))
        ''' <summary>pre-S7 paso 6e, rev6e-11 (user decision of 12-dic, pre_s7\decisiones_usuario.md:171): the slots of
        ''' <see cref="HojasPorRanura"/> whose leaf was CHOSEN BY HAND in «Variant» / «Outfit variant» and kept (the others came out of a
        ''' draw). The anchor carries it (NpcStateResolver.LeveledLeafPin.RanurasAMano): only a leaf chosen by hand is kept while it is only
        ''' «[after quest]» at a new «List level». The view's origin of a choice: the bake's state leaves it empty (nothing in the bake reads
        ''' it; EstadoDelHorneado copies the leaves, not how they were chosen).</summary>
        Public RanurasElegidasAMano As New HashSet(Of Integer)
        ''' <summary>pre-S7 paso 6 §3r (rev6-26, revisor\implementacion_paso6_r1.md): THE MAP of this resolution, list -> the leaf the render
        ''' used for it (the engine keeps one leaf per list for the spawn, shared by every slot and chain that asks it, 0x140309E4E): the lists
        ''' the 13 slots drew (<see cref="HojasPorRanura"/>, the lowest slot's leaf) and the ones asked deeper in a leaf's own chain, drawn once
        ''' (NpcStateResolver.ResolveSingleLeveledTemplate). A leaf 0 is a valid value («no actor», SSE). The app reads which leaf of a list is on
        ''' screen from here and from the slots (MainForm.ResolveLvlnPick_Friend), never from a second law. Not an anchor (the pin carries the
        ''' slots only). The bake without a screen has no map (empty): ComparacionPorValor.DebenDiferirEntreRenderYBake.</summary>
        Public HojasPorLista As New Dictionary(Of UInteger, UInteger)
        ''' <summary>pre-S7 paso 6 (P-LTPT, rv-84): the anchored legendary template (LTPT), 0 = none. Never drawn.</summary>
        Public Legendaria As UInteger
        ''' <summary>pre-S7 paso 6: the notices of this resolution (an anchor that could not come out and was re-rolled, P6-2 / rv-87).</summary>
        Public Avisos As New List(Of String)
        Public WeightThin As Single
        Public WeightMuscular As Single
        Public WeightFat As Single
        ''' <summary>Full NPC_.OBTE/OBTS combinations (every header + payload) — the selector's input (ObjectTemplateSelectorLaw.Resolver,
        ''' pre-S7 paso 6), which elects ONE and walks its Includes/Properties.</summary>
        Public ObjectTemplateCombinations As New List(Of FO4_Base_Library.Canon.IBloque_Combinations)
        ''' <summary>True when the source NPC_ had OBTE present. Robot path activates only if so.</summary>
        Public HasObjectTemplate As Boolean = False
        ''' <summary>NPC.APPR — Attach Parent Slots declared at the actor level. Seeds the
        ''' AP-pool filter in ObjectTemplateResolver. Brahmin: [ap_HornsL, ap_HornsR, ap_PackBase].</summary>
        Public AttachParentSlotFormIDs As New List(Of UInteger)

        ''' <summary>El PRESET DE DIBUJO de este NPC, ya resuelto: lo que se le aplica al dibujarlo, con la
        ''' herencia por el bucket Traits adentro. Se calcula UNA vez en la sede del estado y viaja acá para
        ''' que ningún consumidor vuelva a derivar herencia por su cuenta.
        ''' <para>⛔ SÓLO cuando el NPC HEREDA. Para un no-heredero queda en Nothing y el consumidor sigue
        ''' leyendo la bolsa VIVA de overlays: si acá se le guardara un clon, los dos Cancel de editor —que
        ''' reemplazan la entrada del diccionario SIN re-renderizar— lo dejarían dibujando un preset viejo. La
        ''' decisión sale de <see cref="TraitsSourceFormID"/>, sin centinela.</para>
        ''' <para>⚠️ Es de SÓLO LECTURA para el que lo recibe: mutarlo le cambiaría el dibujo a la plantilla.</para></summary>
        ''' <summary>⛔⛔ LA BASE: el record con el que se DIBUJA este NPC, o sea lo que el juego deja en
        ''' memoria para el — su propio record con los campos del bit 0 traidos de la plantilla.
        ''' <para>Reemplaza a `DibujoHeredado`, que era un PRESET. Ese era el error de fondo del corte 2: se
        ''' unifico QUE overlay se aplica y no SOBRE QUE RECORD se aplica, asi que once consumidores seguian
        ''' pidiendo el record de la plantilla y armando su propia foto. Con la base aca, la herencia se resuelve
        ''' en UN lugar y el overlay vuelve a ser la autoria pelada.</para>
        ''' <para>⛔ Es de SOLO LECTURA. `CloneVisualState` la comparte por REFERENCIA, y el horneado despacha en
        ''' paralelo: escribirle es una carrera. Nadie recibe esta instancia — el que necesite componer sobre ella
        ''' recibe una copia.</para></summary>
        Public RecordBase As NPC_Data = Nothing

        ''' <summary>⛔⛔ LA FECHA DE <see cref="RecordBase"/>: las instancias de parse de las que se armo. Sirve
        ''' para UNA pregunta: ¿la base sigue describiendo los records que la sesion tiene hoy?
        ''' <para>Existe porque `RecordEfectivoParaAutoria` usa `RecordBase` como CACHE para sembrar los editores,
        ''' y un cache sin forma de saber si esta vencido miente en silencio. El caso medido: tras un Save, el
        ''' readback reemplaza la instancia de la cache por el parse del plugin guardado (`_ctx.NpcCache(fid) =
        ''' freshNpc`) y el estado publicado queda describiendo el record ANTERIOR — el usuario reabria Edit Face
        ''' y veia los tints de antes de editar. Re-renderizar lo tapa cuando el render llega hasta el final, pero
        ''' `PublicarEstadoMostrado` corre DESPUES de dibujar y ese camino tiene salidas tempranas (sin base,
        ''' version de pedido vieja, plan sin mallas): con cualquiera de ellas el estado se queda viejo igual.</para>
        ''' <para>⛔⛔ SON DOS CAMPOS PORQUE LA BASE SE DERIVA DE DOS RECORDS: el propio (`BaseArmadaDesde`) y,
        ''' para un heredero, el TERMINAL de la cadena de Traits (`BaseArmadaDesdeTerminal`) — `BaseDeDibujo(npc,
        ''' SombraDelTerminal(terminal))`. Con uno solo el defecto sobrevivia por la plantilla: guardar a la
        ''' PLANTILLA reemplaza SU instancia, el heredero en pantalla no esta en los guardados (asi que no se
        ''' re-renderiza) y su fecha propia seguia coincidiendo ⇒ se servia la base armada con la plantilla vieja.</para>
        ''' <para>⛔ QUE CIERRA Y QUE NO. Cierra los caminos que REEMPLAZAN la instancia: el readback del Save, el
        ''' Reset (que saca de la cache y re-parsea) y cualquier invalidacion de parse. NO cierra la MUTACION EN
        ''' SITIO: el NPC Editor le escribe encima a la instancia cacheada, asi que la referencia sigue siendo la
        ''' misma y el contenido cambio — ahi la frescura la da el re-render que ese camino dispara, con las mismas
        ''' salidas tempranas. Tampoco cierra un overlay del TERMINAL editado sin guardar (misma instancia, otro
        ''' overlay). Comparar por identidad y no por contenido es deliberado: lo que cambia en un readback es la
        ''' INSTANCIA, y dos parses del mismo record son iguales campo a campo y aun asi uno esta vencido.</para>
        ''' <para>⛔ `Nothing` significa SIN FECHA, y sin fecha la base NO se usa: el que proyecta un estado que no
        ''' se publica (el horneado) pasa `Nothing` y la guarda lo trata como vencido. Es la unica forma segura de
        ''' que "no se sabe" no se lea como "fresca".</para></summary>
        Public BaseArmadaDesde As NPC_Data = Nothing

        ''' <summary>La otra mitad de la fecha: la instancia del TERMINAL de Traits de la que se copio el bucket al
        ''' armar <see cref="RecordBase"/>, o `Nothing` cuando el NPC no hereda. Ver
        ''' <see cref="BaseArmadaDesde"/>.</summary>
        Public BaseArmadaDesdeTerminal As NPC_Data = Nothing
    End Class

    Private ReadOnly Property CurrentPreviewMode As PreviewMode
        Get
            If ComboBoxPreviewMode.InvokeRequired Then
                Return CType(ComboBoxPreviewMode.Invoke(Function() ComboBoxPreviewMode.SelectedIndex), PreviewMode)
            End If
            Return CType(Math.Max(0, ComboBoxPreviewMode.SelectedIndex), PreviewMode)
        End Get
    End Property

    Private Sub ComboBoxPreviewMode_SelectedIndexChanged(sender As Object, e As EventArgs) Handles ComboBoxPreviewMode.SelectedIndexChanged
        UniversoDeLaCarga.Tocado("MainForm.ComboBoxPreviewMode_SelectedIndexChanged")
        If _renderHost Is Nothing Then Return
        ' Re-render the currently selected node with new preview mode
        If _renderHost.CurrentBaseState Is Nothing Then Return
        Dim requestVersion = Interlocked.Increment(_previewRequestVersion)
        RenderOnDemandAsync(requestVersion)
    End Sub

    ''' <summary>Toggle the FMRS face bone pose in-place without re-extracting geometry.
    ''' WM-style granular pipeline: mutate the existing RenderIntent, flip Intent.Pose, mark
    ''' RenderDirtyFlags.Pose, InvalidateRender. The pipeline's needsPoseUpdate path re-runs
    ''' the skeleton step and recomputes bone matrices — it does NOT reload shapes.
    '''
    ''' When toggling OFF we pass an EMPTY Poses_class (not Nothing) so that
    ''' FaceBoneSkeletonResolver actually calls AppplyPoseToSkeleton — which runs Reset()
    ''' first (clearing all DeltaTransforms) and then iterates an empty dict. Passing
    ''' Nothing would make the resolver's "If pose IsNot Nothing" guard skip the reset
    ''' and leave the previous deltas pegged on the SkeletonDictionary.</summary>
    Private Sub CheckBoxApplyBoneMorphs_CheckedChanged(sender As Object, e As EventArgs) Handles CheckBoxApplyBoneMorphs.CheckedChanged
        UniversoDeLaCarga.Tocado("MainForm.CheckBoxApplyBoneMorphs_CheckedChanged")
        If _renderHost Is Nothing Then Return
        _renderHost.Toggles = RenderToggles.FromMainCheckBoxes(Me)
        RebuildAndApplyMergedPose()
    End Sub

    ''' <summary>Toggle face FRTRI003 vertex morphs only. Body PIRT morphs are toggled
    ''' independently by CheckBoxBodyTri. The composite is rebuilt every time so the granular
    ''' gates inside (face=this checkbox, body=CheckBoxBodyTri) reflect the latest state.</summary>
    Private Sub CheckBoxApplyVertexMorphs_CheckedChanged(sender As Object, e As EventArgs) Handles CheckBoxApplyVertexMorphs.CheckedChanged
        UniversoDeLaCarga.Tocado("MainForm.CheckBoxApplyVertexMorphs_CheckedChanged")
        If _renderHost Is Nothing Then Return
        _renderHost.Toggles = RenderToggles.FromMainCheckBoxes(Me)
        If _renderHost.LastRenderedState Is Nothing OrElse _renderHost.LastRenderData Is Nothing Then
            Return
        End If
        Dim newResolver = BuildCompositeMorphResolver(_renderHost.LastRenderedState, _renderHost.LastRenderData)
        Dim intent = _previewControl.Intent
        intent.MorphResolver = newResolver
        intent.MarkDirty(RenderDirtyFlags.Morphs, _renderHost.LastRenderData.Shapes)
        _previewControl.InvalidateRender()
    End Sub

    ''' <summary>Toggle body-weight pose (MWGT × BSMS + MRSV + ARMA sculpt aditivo). Triggers granular
    ''' MarkDirty(Pose) — no full reload.</summary>
    Private Sub CheckBoxApplyBodyWeight_CheckedChanged(sender As Object, e As EventArgs) Handles CheckBoxApplyBodyWeight.CheckedChanged
        UniversoDeLaCarga.Tocado("MainForm.CheckBoxApplyBodyWeight_CheckedChanged")
        If _renderHost Is Nothing Then Return
        _renderHost.Toggles = RenderToggles.FromMainCheckBoxes(Me)
        RebuildAndApplyMergedPose()
        ' SSE: el peso (NAM7) NO es bone-scale sino morph de VÉRTICE — LERP _0/_1 del cuerpo +
        ' SkinnyMorph de cabeza/pelo. Además del pase de pose hay que rearmar el composite de morphs.
        RebuildMorphResolverIfSse()
    End Sub

    ''' <summary>Rearma el composite de morphs + MarkDirty(Morphs) SÓLO bajo Skyrim. Lo usan los toggles
    ''' "Body weight" y "Sculpt", que en FO4 son pura pose (bone-scale) pero en SSE son canales de vértice
    ''' dentro del plan de cara / del resolver _0/_1. En FO4 no se llama: sería recomputar morphs al pedo.</summary>
    Private Sub RebuildMorphResolverIfSse()
        If Not RenderToggleLabels.IsSse() Then Return
        If _renderHost.LastRenderedState Is Nothing OrElse _renderHost.LastRenderData Is Nothing Then Return
        Dim newResolver = BuildCompositeMorphResolver(_renderHost.LastRenderedState, _renderHost.LastRenderData)
        Dim intent = _previewControl.Intent
        intent.MorphResolver = newResolver
        intent.MarkDirty(RenderDirtyFlags.Morphs, _renderHost.LastRenderData.Shapes)
        _previewControl.InvalidateRender()
    End Sub

    ''' <summary>Toggle BodySlide vertex morphs (BODYTRI .tri + slider dict). Same granular path
    ''' as CheckBoxApplyVertexMorphs: rebuild MorphResolver via BuildCompositeMorphResolver
    ''' (which now sees the toggle via BuildBodyMorphResolver) + MarkDirty(Morphs) + Invalidate.
    ''' Off = engine reads NifLocalVertices unmorphed for the body shape; face FRTRI003 morphs
    ''' still apply (separate resolver in the composite).</summary>
    Private Sub CheckBoxBodyTri_CheckedChanged(sender As Object, e As EventArgs) Handles CheckBoxBodyTri.CheckedChanged
        UniversoDeLaCarga.Tocado("MainForm.CheckBoxBodyTri_CheckedChanged")
        If _renderHost Is Nothing Then Return
        _renderHost.Toggles = RenderToggles.FromMainCheckBoxes(Me)
        If _renderHost.LastRenderedState Is Nothing OrElse _renderHost.LastRenderData Is Nothing Then Return
        ' Independent of CheckBoxApplyVertexMorphs (face). Composite always rebuilt; the gates
        ' inside (face=CheckBoxApplyVertexMorphs, body=this) decide what each subsection emits.
        Dim newResolver = BuildCompositeMorphResolver(_renderHost.LastRenderedState, _renderHost.LastRenderData)
        Dim intent = _previewControl.Intent
        intent.MorphResolver = newResolver
        intent.MarkDirty(RenderDirtyFlags.Morphs, _renderHost.LastRenderData.Shapes)
        _previewControl.InvalidateRender()
    End Sub

    ''' <summary>Toggle sculpt. FO4 = ARMA SCLP (per-bone scaling): OFF hace que toda shape — incluidos los
    ''' consumidores [A] over-armor que heredarían el SCLP del source — caiga al skeleton base sin amplificador.
    ''' SSE = sculpt per-vértice de RaceMenu (.jslot): OFF deja la cara con los NAM9/NAMA vanilla, sin los
    ''' deltas libres del preset. Toggle diagnóstico para comparar A/B sobre el mismo NPC en los dos juegos.</summary>
    Private Sub CheckBoxApplySculpt_CheckedChanged(sender As Object, e As EventArgs) Handles CheckBoxApplySculpt.CheckedChanged
        UniversoDeLaCarga.Tocado("MainForm.CheckBoxApplySculpt_CheckedChanged")
        If _renderHost Is Nothing Then Return
        _renderHost.Toggles = RenderToggles.FromMainCheckBoxes(Me)
        RebuildAndApplyMergedPose()
        ' SSE: el sculpt de RaceMenu es un canal de VÉRTICE del plan de cara, no una capa de pose.
        RebuildMorphResolverIfSse()
    End Sub

    ''' <summary>Toggle "Render armor". OFF excluye los candidates con bits [A] (41-45) del
    ''' render — útil para ver al NPC con underarmor + body skin sin las piezas combat encima
    ''' y poder detectar visualmente bugs del SCLP. Requiere full re-render porque cambia el
    ''' set de shapes cargados, no sólo poses.</summary>
    Private Sub CheckBoxRenderArmor_CheckedChanged(sender As Object, e As EventArgs) Handles CheckBoxRenderArmor.CheckedChanged
        If _renderHost Is Nothing Then Return
        _renderHost.Toggles = RenderToggles.FromMainCheckBoxes(Me)
        _renderHost.ApplyRenderToggleVisibility()
    End Sub

    ''' <summary>Toggle "Render underarmor". OFF oculta la ropa underarmor (Outfit con BODY/[U])
    ''' Y los gloves de outfit (Outfit con hand bits). Al ocultar la ropa, destapa automáticamente
    ''' el body skin / naked hands subyacentes — replica el efecto in-game `unequipall`.
    ''' Independiente de "Render armor [A]".</summary>
    Private Sub CheckBoxRenderUnderarmor_CheckedChanged(sender As Object, e As EventArgs) Handles CheckBoxRenderUnderarmor.CheckedChanged
        If _renderHost Is Nothing Then Return
        _renderHost.Toggles = RenderToggles.FromMainCheckBoxes(Me)
        _renderHost.ApplyRenderToggleVisibility()
    End Sub

    ''' <summary>Toggle "Render body". OFF oculta el NPC desnudo: body skin (Kind=Skin con BODY,
    ''' que en FO4 cubre torso+piernas+pies), naked hands (Skin con bits hand) y head parts.
    ''' Deja sólo outfits/armor visibles — útil para revisar la silueta de la ropa sola.</summary>
    Private Sub CheckBoxRenderBody_CheckedChanged(sender As Object, e As EventArgs) Handles CheckBoxRenderBody.CheckedChanged
        If _renderHost Is Nothing Then Return
        _renderHost.Toggles = RenderToggles.FromMainCheckBoxes(Me)
        _renderHost.ApplyRenderToggleVisibility()
    End Sub

    ''' <summary>Toggle "Render headwear". OFF oculta cualquier prenda de cabeza/cara (helmets,
    ''' caps, glasses, bandanas, masks — Outfit con bits 30-32/46-49 puros) Y destapa los head parts
    ''' que estaban ocluidos por la occlusion matrix vanilla (pelo bajo casco, barba bajo gas mask,
    ''' etc.). Replica el efecto in-game de quitar el headgear.</summary>
    Private Sub CheckBoxRenderHeadwear_CheckedChanged(sender As Object, e As EventArgs) Handles CheckBoxRenderHeadwear.CheckedChanged
        UniversoDeLaCarga.Tocado("MainForm.CheckBoxRenderHeadwear_CheckedChanged")
        If _renderHost Is Nothing Then Return
        _renderHost.Toggles = RenderToggles.FromMainCheckBoxes(Me)
        ' Rebuild + re-apply morphs so the hair-top zap follows the toggle: headwear ON re-injects the
        ' zap channel (corona zapeada), OFF drops the HairTopZapResolver and ApplyMorphPlan clears the
        ' mask next pass (corona destapada). Same granular Intent.MarkDirty(Morphs) path the vertex-
        ' morph checkboxes use — no full reload. ApplyRenderToggleVisibility still runs afterwards to
        ' hide/show the headwear meshes themselves and the fully-occluded head parts.
        If _renderHost.LastRenderedState IsNot Nothing AndAlso _renderHost.LastRenderData IsNot Nothing Then
            Dim newResolver = BuildCompositeMorphResolver(_renderHost.LastRenderedState, _renderHost.LastRenderData)
            Dim intent = _previewControl.Intent
            intent.MorphResolver = newResolver
            intent.MarkDirty(RenderDirtyFlags.Morphs, _renderHost.LastRenderData.Shapes)
            _previewControl.InvalidateRender()
        End If
        _renderHost.ApplyRenderToggleVisibility()
    End Sub

    ''' <summary>Toggle "Render gore". OFF oculta meatcap shapes (BSSubIndexTriShape sub-segments
    ''' con userSlotID en SECTIONCAP/TORSOCAP del enum NIF, o en el rango Gore 100/102/103 del
    ''' .xrc de BS-OS). Mismo destino visual que las HDPT type=7 Meatcaps que ya se filtran en
    ''' SelectWinningCandidates. ON las muestra para inspección.</summary>
    Private Sub CheckBoxRenderGore_CheckedChanged(sender As Object, e As EventArgs) Handles CheckBoxRenderGore.CheckedChanged
        If _renderHost Is Nothing Then Return
        _renderHost.Toggles = RenderToggles.FromMainCheckBoxes(Me)
        _renderHost.ApplyRenderToggleVisibility()
    End Sub


    Private Async Sub RenderCurrentStateAsyncWrapper()
        Try
            Await RenderCurrentStateAsync(System.Threading.Interlocked.Increment(_previewRequestVersion))
        Catch ex As Exception
            Logger.LogLazy(Function() $"[RENDER] main render failed: {ex.GetType().Name}: {ex.Message}")
        End Try
    End Sub

    ''' <summary>pre-S7 paso 11 (F1-H4): the drawn shapes with their biped piece (PreviewResolutionResult.ShapePieza; -1 = not a biped entry),
    ''' the input of NpcMorphPoseResolver.PonerArreglosDeEscala.</summary>
    Friend Shared Function FormasConPieza(renderData As PreviewResolutionResult) As List(Of (Forma As IRenderableShape, Pieza As Integer))
        Dim r As New List(Of (Forma As IRenderableShape, Pieza As Integer))
        If renderData Is Nothing Then Return r
        For Each sh In renderData.Shapes
            Dim i As Integer = -1
            If sh Is Nothing OrElse Not renderData.ShapePieza.TryGetValue(sh, i) Then i = -1
            If sh IsNot Nothing Then r.Add((sh, i))
        Next
        Return r
    End Function

    ''' <summary>Shared path for FMRS / body-weight toggles: rebuild the merged NPC pose from
    ''' current checkbox state, apply it to the per-NPC SkeletonInstance, and MarkDirty(Pose,
    ''' shapes) so only this NPC's meshes recompute. SkeletonDictionary is already populated
    ''' from the initial render, so BuildMergedNpcPose can parent-walk.</summary>
    Friend Sub RebuildAndApplyMergedPose(Optional host As NpcRenderHost = Nothing)
        If host Is Nothing Then host = _renderHost
        If host.LastRenderedState Is Nothing OrElse host.LastRenderData Is Nothing OrElse host.LastSkeletonInstance Is Nothing Then
            Return
        End If
        Dim fmrsEnabled = host.Toggles.ApplyBoneMorphs
        Dim bwEnabled = host.Toggles.ApplyBodyWeight
        Dim sculptEnabled = host.Toggles.ApplySculpt
        ' Mismo checkbox que fmrsEnabled: bajo Skyrim ese canal gatea los node transforms de RaceMenu
        ' (no hay FMRS). Acá coincide con fmrsEnabled; en BuildRenderPlan no, porque allá fmrs trae
        ' AND'eado el gender-override.
        Dim nodeXfEnabled = host.Toggles.ApplyBoneMorphs
        Dim basePose = _morphPoseResolver.BuildMergedNpcPose(host.LastRenderedState, host.LastRenderData, fmrsEnabled, host.LastSkeletonInstance,
                                                             nodeTransformsEnabled:=nodeXfEnabled)
        ' Los bone-morphs van a la capa MorphDeltaTransform (no a la pose). Así la capa Delta
        ' (pose/animación) queda libre y el morph sobrevive a un futuro ApplyPose por frame.
        host.LastSkeletonInstance.ApplyBoneMorphPose(basePose)
        ' [MOUNTDELTA-PREPASS] Repopular MountDelta desde la cache del render inicial (re-write
        ' idempotente; ApplyBoneMorphPose no borra el mount).
        _mountingResolver.ApplyMountPlanForActor(host.LastSkeletonInstance, host.LastRenderData)
        ' pre-S7 paso 13 (F1-H6, E1): the animation's deltas take the Morph layer as part of their base (HkxPoseImportSession.ArmarPose; its
        ' cache follows SkeletonInstance.VersionDeLaMorph). With a clip on this view its current frame goes again over the new Morph, as the
        ' engine's writer rewrites the node on its next pass (Skyrim SE 0x140BDFA20: only the node transform's scale survives).
        If host Is _renderHost AndAlso _animPlayer IsNot Nothing Then ApplyPoseToLiveSkeletons(_animPlayer.PoseForFrame(CInt(Math.Round(SliderAnimFrame.Value))))

        ' pre-S7 paso 11 (F1-H4): el peso, la NNAM y el sculpt de cada forma, en su arreglo de escala (la paleta del motor), con los checkboxes
        ' actuales. Reemplaza los esqueletos por ARMA, su armado perezoso y el re-ruteo de formas a ellos.
        _morphPoseResolver.PonerArreglosDeEscala(host.LastRenderedState, host.LastRenderData.PiezasDelBiped,
                                                 FormasConPieza(host.LastRenderData), bwEnabled, sculptEnabled)

        Dim intent = host.PreviewCtl.Intent
        ' Camino head-bake: la deformación FMRS y el body-weight de la cabeza ya no viven en los huesos
        ' sino en las POSICIONES horneadas ⇒ hay que refrescar los insumos del servicio (si no, conserva la
        ' firma con la que nació y NO re-hornea) y además marcar Morphs, que es donde corre el provider.
        ' Este es el chokepoint de los DOS caminos que cambian esos insumos sin rearmar el composite:
        ' este mismo Sub (toggles de body-weight / sculpt / FMRS de la main form) y el slider de FMRS del
        ' Edit Face, que llama acá justo antes de su propio MarkDirty (EditFace_Form.FaceRefreshScope.Pose).
        ' headBakeOn = hay un servicio vivo con shapes gateadas en ESTE host (preciso: fuera de FO4 o sin
        ' cabeza horneable el servicio es Nothing y esto queda como un MarkDirty(Pose) normal).
        Dim headBakeOn = host.LastHeadBakeService IsNot Nothing AndAlso host.LastHeadBakeService.RegisteredCount > 0
        If headBakeOn Then RefreshHeadBakeInputs(host)
        intent.MarkDirty(If(headBakeOn, RenderDirtyFlags.Pose Or RenderDirtyFlags.Morphs, RenderDirtyFlags.Pose), host.LastRenderData.Shapes)
        host.PreviewCtl.InvalidateRender()
    End Sub

#Region "Animation bar (combo + Select Animation + play/frames) — live preview on the main render"
    ' El behavior es de la RAZA (ver [[24-anim-behavior-por-raza]]); el clip se reproduce con
    ' HkxPoseImportSession (skeleton del rigName + clip + skeleton vivo del render) y se aplica a la
    ' capa Delta vía SkeletonInstance.ApplyPose. La capa pose/Delta está en IDENTIDAD en el render
    ' normal (los morphs viven en MorphDeltaTransform vía ApplyBoneMorphPose) → la animación tiene esa
    ' capa libre y ResetPose vuelve al estático morph-only. Cache POR RAZA (no por NPC): el behavior
    ' es de la raza, así dos NPCs de la misma raza comparten clips+skeleton (solo se enumera una vez).
    Private Class AnimRaceModel
        Public Clips As List(Of ResolvedAnimationClip)
        Public SkeletonBytes As Byte()
        Public AdditiveDetected As Boolean = False
    End Class
    ' Per race+gender clip-model cache. ConcurrentDictionary because it is filled from BOTH the startup
    ' background preload AND the per-selection background enumeration (and read on the UI thread). Holds
    ' clip METADATA (paths/names) + one ~43 KB Havok skeleton per race — NOT raw animation bytes (those
    ' load on demand when a clip is actually played), so the footprint stays bounded by distinct races.
    Private ReadOnly _animRaceCache As New System.Collections.Concurrent.ConcurrentDictionary(Of String, AnimRaceModel)(StringComparer.OrdinalIgnoreCase)
    ' Race+gender key the anim bar SHOULD show right now (set on the UI thread at selection). A background
    ' enumeration that finishes after the user moved to another race compares against this and skips the
    ' stale combo populate. UI-thread-only.
    Private _animDesiredKey As String = ""
    ' Keys whose background enumeration is in flight — prevents launching a duplicate enumeration when the
    ' user re-selects the same race before its ~16 s walk finishes. UI-thread-only (add at launch, remove
    ' in the BeginInvoke continuation).
    Private ReadOnly _animInFlight As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    Private _animCacheKey As String = ""                ' la clave de la lista en el combo (ResolvedRaceBehavior.ClaveDeLaLista)
    Private _animClips As List(Of ResolvedAnimationClip) = Nothing
    Private _animComboClips As List(Of ResolvedAnimationClip) = Nothing  ' subconjunto del combo (gender + sin 1ª persona); el combo indexa ESTA lista
    Private _animSkeletonBytes As Byte() = Nothing
    Private _animSession As HkxPoseImportSession = Nothing
    ' Playback compartido con WM (reloj + selección de frame por FPS + caché de poses + loop
    ' Application.Idle). El player ES el driver: BeginIdlePlayback/EndIdlePlayback reemplazan al
    ' WinForms Timer y, en cada frame elegido por reloj, llaman OnAnimPlaybackFrame en el hilo UI.
    Private _animPlayer As HkxAnimationPlayer = Nothing
    Private _animSuppress As Boolean = False
    Private _animSuppressMs As Boolean = False          ' al setear NumericAnimFrameMs programáticamente
    ''' <summary>hkbClipGenerator::m_playbackSpeed del clip seleccionado. Se RESUELVE al cargar el
    ''' clip (multiplica el FPS nativo) y desde ahí el usuario puede editar el numeric libremente.
    ''' El SIGNO se guarda aparte porque el numeric sólo admite FPS positivos, y se reinyecta en
    ''' <see cref="SignedFpsFromNumeric"/>. ⛔ Desde el fix de la reversa, un TargetFps negativo SÍ
    ''' reproduce al revés: HkxAnimationPlayer.FrameForNow conserva el signo y sólo coacciona el 0 y el
    ''' no-finito. NO reponer un Math.Abs acá ni en ButtonAnimPlay_Click. Medido: 17,1% de los clips SSE y 5,3% de los FO4 tienen
    ''' playbackSpeed &lt;&gt; 1.0 (0,1x, 10x, 2x, -1x…): no es caso raro, hay que resolverlo siempre.</summary>
    Private _animClipSpeed As Double = 1.0
    Private _animOverBudget As Boolean = False          ' FPS en rojo = render no llega al target

    ' Editor-bar gate durante playback: al pulsar Play se deshabilitan los 10 botones de acción
    ' por-NPC (los mismos de DisableNpcActionControls) y se restauran en el ÚNICO path de stop
    ' (StopAnimPlayback). Se captura el .Enabled de cada botón ANTES de apagarlo para restaurar el
    ' estado exacto que tenían (algunos pueden estar deshabilitados por gating per-NPC). El guard
    ' _editorBarCapturedDuringPlay hace que un Stop sin Play previo (ComboAnim_SelectedIndexChanged /
    ' RefreshAnimBarForCurrentNpc llaman StopAnimPlayback incondicionalmente) sea un no-op.
    Private _editorBarCapturedDuringPlay As Boolean = False
    Private _savedEnabledEditFace As Boolean
    Private _savedEnabledEditBody As Boolean
    Private _savedEnabledEditOutfit As Boolean
    Private _savedEnabledEditNpc As Boolean
    Private _savedEnabledEditHeadParts As Boolean
    Private _savedEnabledLoadLooksmenu As Boolean
    Private _savedEnabledSaveLooksmenu As Boolean
    Private _savedEnabledCopyLook As Boolean
    Private _savedEnabledPasteLook As Boolean
    Private _savedEnabledSavePlugin As Boolean
    Private _savedEnabledBuildCharGen As Boolean
    Private _savedEnabledSaveSceneNif As Boolean
    Private _savedEnabledExportFomod As Boolean

    ''' <summary>Deshabilita/restaura la barra de botones de acción del EDITOR mientras se reproduce
    ''' una animación. NO toca los controles de la barra de animación (Combo/Select/Play/Slider/FPS)
    ''' para que el usuario pueda parar/scrubear durante el playback. Al activar captura el .Enabled
    ''' actual de los 10 botones y los apaga; al desactivar (solo si hubo captura previa) los restaura
    ''' a su valor capturado. Idempotente: el gating per-NPC posterior (LoadNPCOnDemandAsync /
    ''' UpdateEditBodyEnabled / UpdateEditFaceEnabled / DisableNpcActionControls) recalcula el estado
    ''' correcto tras un cambio de selección, sobrescribiendo lo restaurado.</summary>
    Private Sub SetEditorBarEnabledForPlayback(playing As Boolean)
        If playing Then
            _savedEnabledEditFace = ButtonEditFace.Enabled
            _savedEnabledEditBody = ButtonEditBody.Enabled
            _savedEnabledEditOutfit = ButtonEditOutfit.Enabled
            _savedEnabledEditNpc = ButtonEditNpc.Enabled
            _savedEnabledEditHeadParts = ButtonEditHeadParts.Enabled
            _savedEnabledLoadLooksmenu = ButtonLoadLooksmenu.Enabled
            _savedEnabledSaveLooksmenu = ButtonSaveLooksmenu.Enabled
            _savedEnabledCopyLook = ButtonCopyLook.Enabled
            _savedEnabledPasteLook = ButtonPasteLook.Enabled
            _savedEnabledSavePlugin = ButtonSavePlugin.Enabled
            _savedEnabledBuildCharGen = ButtonBuildCharGen.Enabled
            _savedEnabledSaveSceneNif = ButtonSaveSceneNif.Enabled
            _savedEnabledExportFomod = ButtonExportFomod.Enabled
            _editorBarCapturedDuringPlay = True
            ButtonEditFace.Enabled = False
            ButtonEditBody.Enabled = False
            ButtonEditOutfit.Enabled = False
            ButtonEditNpc.Enabled = False
            ButtonEditHeadParts.Enabled = False
            ButtonLoadLooksmenu.Enabled = False
            ButtonSaveLooksmenu.Enabled = False
            ButtonCopyLook.Enabled = False
            ButtonPasteLook.Enabled = False
            ButtonSavePlugin.Enabled = False
            ButtonBuildCharGen.Enabled = False
            ButtonSaveSceneNif.Enabled = False
            ButtonExportFomod.Enabled = False
        ElseIf _editorBarCapturedDuringPlay Then
            ButtonEditFace.Enabled = _savedEnabledEditFace
            ButtonEditBody.Enabled = _savedEnabledEditBody
            ButtonEditOutfit.Enabled = _savedEnabledEditOutfit
            ButtonEditNpc.Enabled = _savedEnabledEditNpc
            ButtonEditHeadParts.Enabled = _savedEnabledEditHeadParts
            ButtonLoadLooksmenu.Enabled = _savedEnabledLoadLooksmenu
            ButtonSaveLooksmenu.Enabled = _savedEnabledSaveLooksmenu
            ButtonCopyLook.Enabled = _savedEnabledCopyLook
            ButtonPasteLook.Enabled = _savedEnabledPasteLook
            ButtonSavePlugin.Enabled = _savedEnabledSavePlugin
            ButtonBuildCharGen.Enabled = _savedEnabledBuildCharGen
            ButtonSaveSceneNif.Enabled = _savedEnabledSaveSceneNif
            ButtonExportFomod.Enabled = _savedEnabledExportFomod
            _editorBarCapturedDuringPlay = False
        End If
    End Sub

    ''' <summary>Refresca la barra de animación al NPC actual. Se llama al INICIO de RenderCurrentStateAsync
    ''' (cubre TODOS los paths de render: wrapper, RenderFromCurrentSelection, etc. — usa CurrentBaseState,
    ''' el NPC que se va a renderizar). Fuerza stop + estático + repuebla el combo (cache por raza) y lo
    ''' deja en "(None)". Imprescindible: al cambiar de NPC el combo NO debe quedar con clips de otra raza.</summary>
    Private Sub RefreshAnimBarForCurrentNpc()
        StopAnimPlayback()
        SetPlayingAnimation(False)
        _animSession = Nothing
        EnsureAnimModelForCurrentNpc()        ' repuebla el combo si cambió la raza (cache por raza)
        _animSuppress = True
        If ComboAnim.Items.Count > 0 Then ComboAnim.SelectedIndex = 0
        _animSuppress = False
        SliderAnimFrame.Enabled = False : NumericAnimFrameMs.Enabled = False : ButtonAnimPlay.Enabled = False
        ' El render que viene reconstruye los SkeletonInstance ⇒ la pose estática aplicada a la capa
        ' Delta se pierde. El combo vuelve a "None" para no MENTIR sobre lo que se está viendo (mismo
        ' criterio que el combo de clips, que también vuelve a "(None - static)" en cada refresh).
        EnsurePoseCatalog(False)
        ResetPoseComboToNone()
        UpdatePoseComboEnabled()
        UpdateExportPoseEnabled()
    End Sub

    ' Resuelve las animaciones de la RAZA del NPC actual y puebla el combo. Cache por raza+gender:
    ' enumerar los behaviors (cargar decenas de .hkx + parsear cientos de clips) se hace UNA vez por
    ' raza; el resto de NPCs de esa raza es un AddRange instantáneo. La resolución NPC→raza es barata.
    ' Lee de CurrentBaseState (NPC seleccionado/a renderizar) — disponible antes que LastRenderedState.
    Private Function EnsureAnimModelForCurrentNpc() As Boolean
        If _renderHost Is Nothing OrElse _pluginManager Is Nothing Then Return False
        Dim st = If(_renderHost.CurrentBaseState, _renderHost.LastRenderedState)
        If st Is Nothing Then Return False
        Dim fid = st.RootNpcFormID
        If fid = 0UI Then Return False
        Try
            ' pre-S7 paso 5 (5.4): el behavior de los rasgos del estado (raza, bit 0 y bit 19 de la misma NPC de rasgos)
            Dim rb = NpcStateFactory.ParaLosRasgos(st, _pluginManager)
            If rb Is Nothing Then Return False
            Dim key = rb.ClaveDeLaLista()
            _animDesiredKey = key
            If key = _animCacheKey AndAlso _animClips IsNot Nothing Then Return _animClips.Count > 0  ' el combo ya muestra esta raza

            ' Cache HIT (preload de arranque, o enumeración de un NPC previo de esta raza) -> poblar combo instantáneo.
            Dim cached As AnimRaceModel = Nothing
            If _animRaceCache.TryGetValue(key, cached) Then
                ApplyAnimModelToCombo(key, cached)
                Logger.LogLazy(Function() $"[ANIM-BAR] NPC 0x{fid:X8} race={rb.RaceEditorID}({key}) cache HIT: {cached.Clips.Count} clips")
                Return cached.Clips.Count > 0
            End If

            ' Cache MISS -> enumerar en un hilo de fondo para que NI el render NI la UI se bloqueen en el walk de
            ' ~16 s. Se muestra un item "enumerando..." en el combo; cuando el walk termina, se marshalea de vuelta y
            ' se puebla SOLO si el usuario sigue en esta raza (_animDesiredKey). Re-seleccionar la misma raza mientras
            ' su walk esta en vuelo es no-op (_animInFlight); el poblado ocurre cuando esa unica enumeracion termina.
            SetAnimComboLoading()
            If _animInFlight.Contains(key) Then Return False
            _animInFlight.Add(key)
            Dim capturedKey = key
            Dim capturedRb = rb
            Dim capturedFid = fid
            System.Threading.Tasks.Task.Run(Sub()
                                                Dim model As AnimRaceModel = Nothing
                                                Try
                                                    model = EnumerateAnimRaceModel(capturedRb)
                                                    _animRaceCache(capturedKey) = model
                                                Catch ex As Exception
                                                    Logger.LogLazy(Function() $"[ANIM-BAR] background enumerate failed key={capturedKey}: {ex.GetType().Name}: {ex.Message}")
                                                End Try
                                                If IsDisposed Then Return
                                                Try
                                                    BeginInvoke(Sub()
                                                                    _animInFlight.Remove(capturedKey)
                                                                    If model IsNot Nothing AndAlso _animDesiredKey = capturedKey Then
                                                                        ApplyAnimModelToCombo(capturedKey, model)
                                                                        Logger.LogLazy(Function() $"[ANIM-BAR] NPC 0x{capturedFid:X8} ({capturedKey}) async populate: {model.Clips.Count} clips")
                                                                    End If
                                                                End Sub)
                                                Catch
                                                End Try
                                            End Sub)
            Return False
        Catch ex As Exception
            Logger.LogLazy(Function() $"[ANIM-BAR] resolve failed: {ex.GetType().Name}: {ex.Message}")
            Return False
        End Try
    End Function

    ''' <summary>Construye el modelo de clips de la raza: el walk de behaviors (~16 s) + enumeracion de clips +
    ''' resolucion del esqueleto Havok. Computo PURO sobre PluginManager + FilesDictionary (read-only), asi que
    ''' es seguro en un hilo de fondo (lo llaman el preload de arranque y el path de miss por seleccion, ambos
    ''' off-UI). La deteccion de flags aditivos se difiere a su propio Task (muta los clips in-place; no hace
    ''' falta para las etiquetas del combo).</summary>
    Private Function EnumerateAnimRaceModel(rb As ResolvedRaceBehavior) As AnimRaceModel
        Dim loader As Func(Of String, Byte()) = AddressOf LoadAnimHkxBytes
        Dim model As New AnimRaceModel With {
            .Clips = BehaviorClipEnumerator.EnumerateClips(rb, loader).
                        OrderBy(Function(c) NpcManagerFormat.AnimClipLabel(c), StringComparer.OrdinalIgnoreCase).ToList(),
            .SkeletonBytes = LoadAnimHkxBytes(BehaviorClipEnumerator.ResolveHavokSkeleton(rb, loader))
        }
        Logger.LogLazy(Function() $"[ANIM-BAR] enumerated race ({rb.RaceEditorID}): {model.Clips.Count} clips, skeletonBytes={If(model.SkeletonBytes Is Nothing, 0, model.SkeletonBytes.Length)}")
        If Not model.AdditiveDetected Then
            model.AdditiveDetected = True
            Dim clipsRef = model.Clips
            System.Threading.Tasks.Task.Run(Sub()
                                                Try
                                                    BehaviorClipEnumerator.DetectHkxFlags(clipsRef, AddressOf LoadAnimHkxBytes)
                                                Catch
                                                End Try
                                            End Sub)
        End If
        Return model
    End Function

    ''' <summary>Puebla el combo de animaciones desde un modelo de raza (cacheado). SOLO hilo UI. Setea las listas
    ''' paralelas _animClips/_animComboClips que el picker y el indice de seleccion de clip usan.</summary>
    Private Sub ApplyAnimModelToCombo(key As String, model As AnimRaceModel)
        _animClips = model.Clips
        _animSkeletonBytes = model.SkeletonBytes
        _animCacheKey = key
        ' Combo plano = TODO (sin filtros de genero/1a-persona; el filtrado vive solo en el picker). Lista paralela
        ' propia para que el remap de indices y el add-if-missing del picker sigan andando uniformemente.
        _animComboClips = _animClips.ToList()
        Dim _swC As System.Diagnostics.Stopwatch = If(Logger.Enabled, System.Diagnostics.Stopwatch.StartNew(), Nothing)
        _animSuppress = True
        ComboAnim.BeginUpdate()
        ComboAnim.Items.Clear()
        ' index 0 is always «no animation»; a race whose project has none (the workshop mannequins) says so
        ComboAnim.Items.Add(If(_animComboClips.Count = 0, "(no animations for this race)", "(None - static)"))
        ComboAnim.Items.AddRange(_animComboClips.Select(Function(c) CObj(NpcManagerFormat.AnimClipLabel(c))).ToArray())
        ComboAnim.SelectedIndex = 0
        ComboAnim.EndUpdate()
        ComboAnim.Enabled = True   ' re-enable after a background load finished (no-op on the instant cache-hit path)
        _animSuppress = False
        UpdatePoseComboEnabled()   ' el combo quedó en "(None - static)" ⇒ la pose estática vuelve a mandar
        Dim cnt = _animComboClips.Count
        Logger.LogLazy(Function() $"[PERF-AC] ApplyAnimModelToCombo populate {cnt} items = {_swC.ElapsedMilliseconds}ms")
    End Sub

    ''' <summary>Muestra un item transitorio "enumerando..." en el combo mientras corre la enumeracion de fondo de
    ''' la raza. Limpia las listas paralelas de clips para que una seleccion de clip durante la carga sea no-op.
    ''' SOLO hilo UI.</summary>
    Private Sub SetAnimComboLoading()
        _animClips = Nothing
        _animComboClips = Nothing
        _animCacheKey = ""
        _animSuppress = True
        ComboAnim.BeginUpdate()
        ComboAnim.Items.Clear()
        ComboAnim.Items.Add("(enumerating animations...)")
        ComboAnim.SelectedIndex = 0
        ComboAnim.EndUpdate()
        ComboAnim.Enabled = False   ' no interaction while the background behavior walk runs (only on a genuine cache miss)
        _animSuppress = False
    End Sub

    ''' <summary>Background warm-up of the anim-clip cache for the DISTINCT race+gender combos present in the
    ''' loaded NPCs, started once after the NPC tree is built. Each distinct race is enumerated at most once
    ''' (the per-selection miss path shares the same ConcurrentDictionary, so it never double-enumerates a race
    ''' already warmed here). Runs entirely off the UI thread; failures per-race are swallowed (that race just
    ''' falls back to the lazy miss path). Bounded memory: clip metadata for the races actually in the load
    ''' order, no raw animation bytes.</summary>
    ''' <summary>The keywords the warm-up keys the list with: the KWDA of the end of the Use Keywords chain (TPTA Keywords, or TPLT), like the
    ''' materialized shadow of the render state (NpcTemplateMaterializer, NPC_TemplateCategory.Keywords). A chain ending in a leveled list is
    ''' sorted only by the render state: the warm-up stops there (its key then misses and the selection enumerates).
    ''' <para>§3q (G12-a2, user decision of 9-dic, pre_s7\decisiones_usuario.md:146): the chain is walked by THE ONE SEAT of chains
    ''' (NpcTemplateMaterializer.ResolverCadena, category Keywords: TPTA[12] or TPLT link by link, 0x1406580A0 / 0x140664FC0, Keywords
    ''' i = 12 0x14065852C..56E; re\paso5\afd\re_afd_actor.md:54-59) with a leaf policy that gives no leaf for a list (0), which is where
    ''' the walk stops; the source's KWDA is the key. Before, a walker of its own (paso 5) duplicated the seat.</para></summary>
    Private Function PalabrasParaPrecalentar(npc As NPC_Data) As List(Of UInteger)
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return New List(Of UInteger)
        Dim r = NpcTemplateMaterializer.ResolverCadena(npc, NPC_TemplateCategory.Keywords, AddressOf _ctx.GetParsedNpc,
                                                       Function(ranura As NPC_TemplateCategory, lista As UInteger) 0UI,
                                                       NpcTemplateHelpers.FirmaDeRecord(_pluginManager))
        Dim fuente = If(r.Source, npc)
        Return If(fuente.Record Is Nothing, New List(Of UInteger), fuente.Record.PalabrasClave())
    End Function

    Private Sub PreloadAnimRacesInBackground()
        If _pluginManager Is Nothing Then Return
        Dim npcs = _allNPCs.ToList()   ' snapshot on the UI thread
        If npcs.Count = 0 Then Return
        System.Threading.Tasks.Task.Run(Sub()
                                            Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
                                            Dim done As Integer = 0
                                            For Each npc In npcs
                                                Try
                                                    ' pre-S7 paso 5: la NPC de rasgos de los registros (sólo calienta la caché: la clave es la de la ley)
                                                    Dim rasgos = RaceBehaviorResolver.NpcDeRasgos(npc.Record, _pluginManager)
                                                    If rasgos Is Nothing Then Continue For
                                                    Dim rb = RaceBehaviorResolver.Resolver(rasgos.Race, rasgos.ConfigurationFlagsFemale, RaceBehaviorResolver.AnimacionesDelOtroSexo(rasgos), PalabrasParaPrecalentar(npc), _pluginManager)
                                                    If rb Is Nothing Then Continue For
                                                    Dim key = rb.ClaveDeLaLista()
                                                    If Not seen.Add(key) Then Continue For         ' each key of the list law once
                                                    If _animRaceCache.ContainsKey(key) Then Continue For
                                                    _animRaceCache(key) = EnumerateAnimRaceModel(rb)
                                                    done += 1
                                                Catch
                                                End Try
                                            Next
                                            Dim doneCopy = done, distinctCopy = seen.Count
                                            Logger.LogLazy(Function() $"[ANIM-BAR] preload done: {doneCopy} enumerated, {distinctCopy} distinct race+gender, {_animRaceCache.Count} cached")
                                        End Sub)
    End Sub

    ' Activa/desactiva el modo "reproduciendo animación" del control de render (como WM): cuando está
    ' activo, los frames se aplican como cambio de POSE solamente — sin reset de cámara ni recompute de
    ' bounds (Render.vb) → updates eficientes. Se apaga al volver a estático o al cambiar de NPC.
    Private Sub SetPlayingAnimation(value As Boolean)
        If _renderHost IsNot Nothing AndAlso _renderHost.PreviewCtl IsNot Nothing Then _renderHost.PreviewCtl.PlayingAnimation = value
    End Sub

    ' Combo plano = TODO (incluye los clips de 1ª persona, que el picker oculta por defecto). Como acá NO hay
    ' filtro, marcamos "1st-person" en el texto para distinguir los clips de cámara/viewmodel (inútiles para
    ' preview de NPC). Sufijo, no prefijo, para no alterar el orden alfabético por nombre del combo.
    ' Carga un .hkx por path lógico (Data-relativo): prueba con/sin "Meshes\" y .hkx/.hkt vía FilesDictionary.
    Private Function LoadAnimHkxBytes(path As String) As Byte()
        Return BehaviorClipEnumerator.LoadFirstHkxCandidate(AddressOf LoadHkxKeyBytes, path)
    End Function

    ' Loader de UNA key contra FilesDictionary (Nothing si falta/vacía/error).
    Private Function LoadHkxKeyBytes(key As String) As Byte()
        Dim loc As FilesDictionary_class.File_Location = Nothing
        If FilesDictionary_class.Dictionary.TryGetValue(key, loc) AndAlso loc IsNot Nothing Then
            Try
                Dim b = loc.GetBytes()
                If b IsNot Nothing AndAlso b.Length > 0 Then Return b
            Catch
            End Try
        End If
        Return Nothing
    End Function

    Private Sub ButtonSelectAnim_Click(sender As Object, e As EventArgs) Handles ButtonSelectAnim.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonSelectAnim_Click")
        If Not EnsureAnimModelForCurrentNpc() Then
            MsgBox("No animations resolved for the current NPC (load/render an NPC first).", vbInformation Or vbOKOnly, "Animations")
            Return
        End If
        Dim current = TryCast(If(ComboAnim.SelectedIndex > 0, _animComboClips(ComboAnim.SelectedIndex - 1), Nothing), ResolvedAnimationClip)
        Dim isFemale = _animCacheKey.Contains("|anim F|", StringComparison.Ordinal)   ' el sexo de animación del NPC actual (ResolvedRaceBehavior.ClaveDeLaLista)
        Using dlg As New AnimationPicker_Form(_animClips, isFemale, current)
            If dlg.ShowDialog(Me) = DialogResult.OK AndAlso dlg.SelectedClip IsNot Nothing Then
                Dim picked = dlg.SelectedClip
                Dim pos = _animComboClips.IndexOf(picked)
                If pos < 0 Then
                    ' el clip elegido está filtrado fuera del combo (p.ej. el usuario destildó género en el picker):
                    ' lo agregamos al combo para poder seleccionarlo/representarlo.
                    _animComboClips.Add(picked)
                    ComboAnim.Items.Add(NpcManagerFormat.AnimClipLabel(picked))
                    pos = _animComboClips.Count - 1
                End If
                ComboAnim.SelectedIndex = pos + 1
            End If
        End Using
    End Sub

    Private Sub ComboAnim_DropDown(sender As Object, e As EventArgs) Handles ComboAnim.DropDown
        UniversoDeLaCarga.Tocado("MainForm.ComboAnim_DropDown")
        EnsureAnimModelForCurrentNpc()
    End Sub

    Private Sub ComboAnim_SelectedIndexChanged(sender As Object, e As EventArgs) Handles ComboAnim.SelectedIndexChanged
        If _animSuppress Then Return
        StopAnimPlayback()
        If ComboAnim.SelectedIndex <= 0 OrElse _animComboClips Is Nothing Then
            QuitarAvisoDeClip()
            ResetAnimToTPose()
            Return
        End If
        ' Hay clip ⇒ la capa Delta pasa a ser del player: la pose estática se apaga (combo a "None" +
        ' deshabilitado, igual que WM). Se limpia ACÁ y no dentro de SelectAnimationClip para que un
        ' clip que falla al cargar tampoco deje puesta una pose que el combo ya no está mostrando.
        ClearStaticPoseForAnimation()
        SelectAnimationClip(_animComboClips(ComboAnim.SelectedIndex - 1))
        UpdatePoseComboEnabled()
        UpdateExportPoseEnabled()   ' cubre el clip cargado OK y también los aborts de SelectAnimationClip
    End Sub

    ''' <summary>TODO ABORTO DE ESTE METODO TIENE QUE PASAR POR ACA. Si un aborto deja
    ''' <c>_animSession</c> con la sesion del clip ANTERIOR, el resultado no es "no pasa nada": es que
    ''' "Export pose…" queda HABILITADO —su gate mira <c>_animSession IsNot Nothing</c>— y exporta los
    ''' huesos del clip viejo con el NOMBRE del clip nuevo, porque <c>SuggestedExportPoseName</c> y el log
    ''' salen de <c>ComboAnim.SelectedIndex</c>, no de la sesion. Eso escribe una pose mal etiquetada en el
    ''' XML COMPARTIDO con Wardrobe Manager, y el preview sigue mostrando la animacion vieja con el combo
    ''' diciendo otra cosa.
    ''' <para>Pasa de verdad: un clip que el behavior graph declara pero cuyo .hkx no esta instalado
    ''' (DLC o mod ausente) hace que <c>LoadAnimHkxBytes</c> devuelva Nothing.</para>
    ''' <para>Los tres caminos (el <c>Catch</c> y los dos early-returns) tienen que limpiar TANTO
    ''' <c>_animSession</c> COMO <c>_animPlayer</c> — dejar alguno afuera deja controles de la barra
    ''' de transporte vivos que no hacen nada.</para></summary>
    ''' <param name="aviso">What the status bar says; Nothing when no clip was asked for (there is no actor in the view).</param>
    Private Sub AbortarSeleccionDeClip(motivo As String, aviso As String)
        AvisarClipNoReproducido(aviso)
        _animSession = Nothing
        _animPlayer = Nothing
        ' HAY QUE APAGAR LA BARRA DE TRANSPORTE (slider/FPS/▶): dejarlos con el rango del clip ANTERIOR
        ' los deja "vivos" pero muertos (arrastrar el slider entra en `ApplyAnimFrame` y sale en seco
        ' por `_animPlayer Is Nothing`; ▶ no encuentra rama), y con `ComboPose` deshabilitado tampoco
        ' hay forma de recuperarlos salvo volver a "(None - static)" a mano.
        ' No se puede llamar `ResetAnimToTPose` entera: esa además resetea la pose del esqueleto y
        ' re-renderiza, y un clip que no cargó no tiene por qué tirar abajo lo que se está viendo.
        SliderAnimFrame.Enabled = False : NumericAnimFrameMs.Enabled = False : ButtonAnimPlay.Enabled = False
        Logger.LogLazy(Function() $"[ANIM-BAR] SelectAnimationClip abort: {motivo}")
    End Sub

    ''' <summary>The notice of a clip that is not played, in the status bar, with the text it covered: the next clip that plays, or "(None - static)", takes it away
    ''' (<see cref="QuitarAvisoDeClip"/>).</summary>
    Private _avisoDeClip As String, _estadoAntesDelAviso As String

    Private Sub AvisarClipNoReproducido(aviso As String)
        QuitarAvisoDeClip()
        If String.IsNullOrEmpty(aviso) Then Return
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode clip-notice directed mutant: the abort says nothing on screen (the app before 19-dec)
        If NpcGateMutant.Activo("clip-notice-silent") Then Return
#End If
        _estadoAntesDelAviso = ToolStripStatusLabel1.Text
        ' the combo shows the clip that was asked for and the view keeps the pose it had: the notice says it
        _avisoDeClip = aviso & If(aviso.EndsWith("."c), "", ".") & " The view keeps its previous pose."
        SetStatus(_avisoDeClip)
    End Sub

    Private Sub QuitarAvisoDeClip()
        If _avisoDeClip IsNot Nothing AndAlso ToolStripStatusLabel1.Text = _avisoDeClip Then SetStatus(_estadoAntesDelAviso)
        _avisoDeClip = Nothing
    End Sub

    Private Sub SelectAnimationClip(clip As ResolvedAnimationClip)
        If clip Is Nothing OrElse _renderHost Is Nothing OrElse _renderHost.LastSkeletonInstance Is Nothing Then
            AbortarSeleccionDeClip($"clip={(clip IsNot Nothing)} host={(_renderHost IsNot Nothing)} liveSkel={(_renderHost?.LastSkeletonInstance IsNot Nothing)}", Nothing)
            Return
        End If
        Dim liveBones = _renderHost.LastSkeletonInstance.SkeletonDictionary.Count
        ' pre-S7 paso 5 (5.1): el UNICO esqueleto de la sesion es el rig del personaje del proyecto que eligio la ley para este actor
        ' (_animSkeletonBytes, el del modelo de la lista): el juego liga todo clip contra el rig del personaje (FO4 0x1415595D0, SSE
        ' 0x140B1D750), nunca contra el del actor de origen del archivo.
        Logger.LogLazy(Function() $"[ANIM-BAR] select clip='{clip.ClipName}' file='{clip.AnimationFile}' rig=({If(_animSkeletonBytes Is Nothing, 0, _animSkeletonBytes.Length)}b) roles=[{String.Join(",", clip.Roles)}] list={_animCacheKey} liveBones={liveBones}")
        Dim clipBytes = LoadAnimHkxBytes(clip.AnimationFile)
        If clipBytes Is Nothing Then
            ' El caso real: el behavior graph declara el clip pero el .hkx no esta instalado.
            AbortarSeleccionDeClip($"clip not found: {clip.AnimationFile}", $"Clip not played: {clip.AnimationFile} is not installed.")
            Return
        End If
        Try
            _animSession = HkxPoseImportSession.Create(_animSkeletonBytes, clipBytes, _renderHost.LastSkeletonInstance, clip.AnimationFile, _animCacheKey,
                                                       clip.Generador, additiveHint:=clip.IsAdditive)
            _animPlayer = New HkxAnimationPlayer(_animSession) With {.PoseName = "Animation"}
            Logger.LogLazy(Function() $"[ANIM-BAR] session OK frames={_animSession.FrameCount} tracks={_animSession.TrackCount} frameDur={_animSession.FrameDuration:0.####} skelSrc={_animSession.SkeletonSource}")
        Catch ex As Exception
            ' a refusal of the gate says why by itself ("Not played: ..."); any other failure is technical: the detail goes to the log
            AbortarSeleccionDeClip($"session create FAILED clip='{clip.AnimationFile}': {ex.GetType().Name}: {ex.Message} {TryCast(ex, ClipNoReproducibleException)?.Cita}",
                                   If(TypeOf ex Is ClipNoReproducibleException, ex.Message, $"Clip not played: {clip.AnimationFile} could not be read."))
            Return
        End Try
        QuitarAvisoDeClip()
        ' Clip seleccionado = PAUSADO en frame 0 (no es "playing"). PlayingAnimation sigue la lógica
        ' del botón Play (True solo al reproducir), igual que WM — si no, el RenderTimer queda parado
        ' en pausa y no se puede rotar/zoom. Acá NO se setea True.
        ' El motor NO reproduce el tramo que el hkbClipGenerator recorta (cropStart/cropEnd), ni loopea un
        ' clip PING_PONG: rebota. Las dos cosas las resuelve el player; acá solo se le pasan los SEGUNDOS
        ' declarados y se lee el rango que salga. ⛔ Este metodo NO divide: toda la aritmetica vive en
        ' SetPlayableRange, para que el snap y el clamp esten en un solo lugar.
        _animPlayer.SetPlayableRange(clip.CropStartLocalTime, clip.CropEndLocalTime)
        _animPlayer.PingPong = clip.IsPingPong
        Dim primerFrame = _animPlayer.FirstPlayableFrame
        Dim ultimoFrame = _animPlayer.LastPlayableFrame
        _animSuppress = True
        ' ⛔ Maximum PRIMERO: el setter de Minimum hace `If _maximum < _minimum Then _maximum = _minimum`
        ' (TinySliderTextBox.vb:104), asi que subir el minimo con el maximo viejo abajo lo ARRASTRA. Y el
        ' setter de Value levanta ValueChanged (:146): por eso las tres van dentro del mismo _animSuppress.
        SliderAnimFrame.Maximum = ultimoFrame
        SliderAnimFrame.Minimum = primerFrame
        SliderAnimFrame.Value = primerFrame
        _animSuppress = False
        ' ⛔ > Minimum, no > 0: con crop el minimo deja de ser 0, y un clip cuyo rango honrado sea de UN
        ' solo frame en un indice > 0 habilitaria Play sobre algo congelado (OnAppIdle girando en Sleep(1)).
        ' Medido: 155 de 212 clips con crop dejan Minimum > 0, y hay 3 clips vanilla con rango de 1 frame
        ' (Actors\LibertyPrime\Animations\Idle.hkx, clips Equip y Unequip). Que esos queden sin transporte
        ' es engine-faithful: el motor tampoco tiene nada que reproducir ahi.
        SliderAnimFrame.Enabled = ultimoFrame > primerFrame
        NumericAnimFrameMs.Enabled = ultimoFrame > primerFrame
        ButtonAnimPlay.Enabled = ultimoFrame > primerFrame
        ' Velocidad AUTORADA del clip. ⛔ La ley de "que velocidad se reproduce de verdad" (0/NaN/Inf => x1,
        ' el resto tal cual CON SIGNO) vive en UN solo lugar: BehaviorClipEnumerator.VelocidadEfectiva, que
        ' deja el resultado en clip.VelocidadReproduccion. Es la MISMA que usa la clave del dedup. Repetirla
        ' aca las acoplaba por convencion: el dia que una cambiara, el dedup separaria variantes que se
        ' reproducen igual (o al reves) y ningun gate lo veria.
        _animClipSpeed = CDbl(clip.VelocidadReproduccion)
        ApplyAnimPlaybackInterval()   ' FPS por defecto = FPS nativo × playbackSpeed (editable después)
        ApplyAnimFrame(primerFrame)
        ' Al cambiar de clip, re-encuadra la cámara RESPETANDO los flags de cámara (Settings_Camara:
        ' FreezeCamera / ResetZoom / ResetAngles) — igual que WM/el pipeline en selección. ResetCamera()
        ' sin Force honra esos flags (si FreezeCamera está on, no toca la cámara).
        If _renderHost?.PreviewCtl IsNot Nothing Then
            _renderHost.PreviewCtl.ResetCamera()
            _renderHost.PreviewCtl.UpdateRequired = True
            _renderHost.PreviewCtl.RefreshRender()
        End If
    End Sub

    ' Default del FPS desde el FrameDuration del clip (editable por el usuario), igual que WM
    ' (ApplyHkxPlaybackInterval). El timer corre a ≤16ms y el player consulta el reloj de pared.
    Private Sub ApplyAnimPlaybackInterval()
        Dim fps As Double = 30.0
        If _animPlayer IsNot Nothing AndAlso _animPlayer.NativeFps > 0.0 Then fps = _animPlayer.NativeFps
        ' El playbackSpeed del clip se RESUELVE acá dentro del FPS. El numeric queda con el valor ya
        ' resuelto para que el usuario lo pueda cambiar a mano desde ahí.
        fps = fps * Math.Abs(_animClipSpeed)
        fps = Math.Min(CDbl(NumericAnimFrameMs.Maximum), Math.Max(CDbl(NumericAnimFrameMs.Minimum), fps))
        _animSuppressMs = True
        NumericAnimFrameMs.Value = CDec(Math.Round(fps, MidpointRounding.AwayFromZero))
        _animSuppressMs = False
        If _animPlayer IsNot Nothing Then _animPlayer.TargetFps = SignedFpsFromNumeric()
    End Sub

    ''' <summary>FPS del numeric con el SIGNO del playbackSpeed autorado: negativo = el clip va al revés.</summary>
    Private Function SignedFpsFromNumeric() As Double
        Dim fps = Math.Max(1.0, CDbl(NumericAnimFrameMs.Value))
        Return If(_animClipSpeed < 0.0, -fps, fps)
    End Function

    Private Sub NumericAnimFrameMs_ValueChanged(sender As Object, e As EventArgs) Handles NumericAnimFrameMs.ValueChanged
        If _animSuppressMs Then Return
        Dim fps = SignedFpsFromNumeric()   ' el numeric es FPS; el signo sale del playbackSpeed del clip
        If _animPlayer IsNot Nothing Then
            _animPlayer.TargetFps = fps
            ' Reanclar el reloj al frame actual para que el cambio de FPS no pegue un salto.
            If _animPlayer.IsPlaying Then _animPlayer.Rebase(CInt(Math.Round(SliderAnimFrame.Value)))
        End If
    End Sub

    ''' <summary>True si el player está reproduciendo (reemplaza el viejo _animPlayTimer.Enabled).</summary>
    Private Function IsAnimPlayingNow() As Boolean
        Return _animPlayer IsNot Nothing AndAlso _animPlayer.IsPlaying
    End Function

    ''' <summary>Aplica UNA pose a los tres juegos de esqueletos vivos del render: el del cuerpo, el de
    ''' la cabeza (body-weight-free — si no, la cabeza FaceGen y los head parts quedan flotando) y los
    ''' clones per-ARMA del sculpt. La pose es por NOMBRE de hueso, así que el mismo objeto sirve para
    ''' los tres. <c>ApplyPose</c> toca SOLO la capa DeltaTransform ⇒ el morph (MorphDelta) y el mount
    ''' sobreviven. Compartido por el frame de animación y por el combo de pose estática — que por eso
    ''' mismo son EXCLUYENTES: escriben la misma capa.</summary>
    Private Sub ApplyPoseToLiveSkeletons(pose As Poses_class)
        If _renderHost Is Nothing OrElse _renderHost.LastSkeletonInstance Is Nothing Then Return
        _renderHost.LastSkeletonInstance.ApplyPose(pose)
    End Sub

    Private Sub ApplyAnimFrame(frame As Integer)
        If _animPlayer Is Nothing OrElse _renderHost Is Nothing OrElse _renderHost.LastSkeletonInstance Is Nothing OrElse _renderHost.LastRenderData Is Nothing Then Return
        Try
            ' La pose la memoiza `HkxPoseImportSession.BuildPose`, por (frame, nombre) → scrub/play
            ' barato. ⛔ El player NO tiene cache propia: tenia una SEGUNDA sobre la misma llamada, con
            ' otra clave, y por eso una devolvia la pose renombrada y la otra la vieja.
            ' La pose es por nombre de bone
            ' → se aplica igual al skeleton base y a los clones per-ARMA (sculpt). ApplyPose toca SOLO
            ' la capa DeltaTransform → el morph (MorphDelta) y el mount sobreviven.
            Dim pose = _animPlayer.PoseForFrame(frame)
            ApplyPoseToLiveSkeletons(pose)
            ' [ANIM-BONE-DIAG] Diagnóstico (no fix): para resolver chunks (cabeza/brazos Assaultron) dumpea
            ' por frame los bones de chunk — world final + mount (con rotación) + delta de la animación.
            ' Así se ve si el mount tiene rotación (eje de la anim mal) o cómo la pose mueve el chunk.
            ' Scrub a un frame da 1 dump limpio; en play se samplea 1 de cada 30 para no spamear.
            If Logger.Enabled AndAlso (Not IsAnimPlayingNow() OrElse frame Mod 30 = 0) Then
                Dim instD = _renderHost.LastSkeletonInstance
                ' Formatea un Transform COMPLETO (R 3×3 + T + Scale) para hacer la math offline con las
                ' convenciones reales. Nothing = "I".
                Dim fmt = Function(t As Transform_Class) As String
                              If t Is Nothing Then Return "I"
                              Dim r = t.Rotation, tt = t.Translation
                              Return $"R[{r.M11:F4},{r.M12:F4},{r.M13:F4}|{r.M21:F4},{r.M22:F4},{r.M23:F4}|{r.M31:F4},{r.M32:F4},{r.M33:F4}] T({tt.X:F3},{tt.Y:F3},{tt.Z:F3}) S={t.Scale:F4}"
                          End Function
                ' TODOS los huesos del esqueleto (no un subset): ver todo para no diagnosticar a ciegas.
                For Each kvpBone In instD.SkeletonDictionary
                    Dim bn = kvpBone.Key
                    Dim hb = kvpBone.Value
                    If hb Is Nothing Then Continue For
                    Dim bnL = bn, frL = frame
                    Dim oS = fmt(hb.OriginalLocaLTransform), mS = fmt(hb.MountDeltaTransform), dS = fmt(hb.DeltaTransform), phS = fmt(hb.MorphDeltaTransform)
                    Dim bw = hb.OriginalGetGlobalTransform.Translation, pw = hb.GetGlobalTransform.Translation
                    ' Padre: nombre + world POSE (para reconstruir la jerarquía/cascada real del app).
                    Dim parName = "<root>"
                    Dim parPwS = "n/a"
                    If hb.Parent IsNot Nothing Then
                        parName = hb.Parent.BoneName
                        Dim ppw = hb.Parent.GetGlobalTransform.Translation
                        parPwS = $"({ppw.X:F3},{ppw.Y:F3},{ppw.Z:F3})"
                    End If
                    Dim parNameL = parName, parPwSL = parPwS
                    Logger.LogLazy(Function() $"[ANIM-BONE] f={frL} '{bnL}' parent='{parNameL}'{Environment.NewLine}    O    ={oS}{Environment.NewLine}    Mount={mS}{Environment.NewLine}    Morph={phS}{Environment.NewLine}    Delta={dS}{Environment.NewLine}    parentPoseW.T={parPwSL}  bindWorld.T=({bw.X:F3},{bw.Y:F3},{bw.Z:F3})  poseWorld.T=({pw.X:F3},{pw.Y:F3},{pw.Z:F3})")
                Next
            End If
            ' Solo POSE dirty (no recarga geometría/materiales). Con PlayingAnimation=True el control
            ' omite reset de cámara y recompute de bounds → update eficiente como WM.
            _renderHost.PreviewCtl.Intent.MarkDirty(RenderDirtyFlags.Pose, _renderHost.LastRenderData.Shapes)
            _renderHost.PreviewCtl.InvalidateRender()
        Catch ex As Exception
            Logger.LogLazy(Function() $"[ANIM-BAR] ApplyAnimFrame({frame}) FAILED: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}")


        End Try
    End Sub

    ' "(None)" = estático: limpia SOLO la capa pose/Delta (ResetPose) → queda el morph (MorphDelta) +
    ' mount. Vuelve a modo normal del control (PlayingAnimation=False).
    Private Sub ResetAnimToTPose()
        StopAnimPlayback()
        _animSession = Nothing
        _animPlayer = Nothing
        _animClipSpeed = 1.0
        SliderAnimFrame.Enabled = False : NumericAnimFrameMs.Enabled = False : ButtonAnimPlay.Enabled = False
        If _renderHost Is Nothing OrElse _renderHost.LastSkeletonInstance Is Nothing OrElse _renderHost.LastRenderData Is Nothing Then
            SetPlayingAnimation(False)
            Return
        End If
        _renderHost.LastSkeletonInstance.ResetPose()
        _renderHost.PreviewCtl.Intent.MarkDirty(RenderDirtyFlags.Pose, _renderHost.LastRenderData.Shapes)
        _renderHost.PreviewCtl.InvalidateRender()
        SetPlayingAnimation(False)
        ' Sin clip la capa Delta vuelve a estar libre ⇒ el combo de pose estática se re-habilita.
        UpdatePoseComboEnabled()
        UpdateExportPoseEnabled()   ' sin sesión no hay frame que exportar
    End Sub

    ' ── Static pose combo ────────────────────────────────────────────────────────────────────────
    ' Puerto de la lógica de Wardrobe Manager (ComboBoxPoses + SliderPresetCollection.LoadPoses*):
    ' mismo catálogo (identidad + SAM JSON + BodySlide/WM XML), mismas etiquetas (Poses_class.ToString)
    ' y misma resolución de rutas (ver PoseCatalog).
    ' La pose y la animación escriben la MISMA capa (DeltaTransform vía ApplyPose), así que son
    ' excluyentes: el combo sólo vive mientras la barra está en "(None - static)". Al elegir un clip
    ' vuelve a "None" y se deshabilita; al volver a estático se re-habilita.
    Private _poseCatalog As PoseCatalog = Nothing
    ' Clave de las RUTAS con las que se construyó el catálogo ("<juego>|<samDir>|<bsPoseDir>"): si el
    ' usuario cambia el exe de BodySlide (Edit Body → BodySlide) o el juego, cambia la clave y se relee.
    Private _poseCatalogKey As String = ""
    Private _poseSuppress As Boolean = False
    ' True cuando hay una pose NO identidad puesta en la capa Delta. Evita el render de más al limpiar
    ' (elegir un clip con el combo ya en "None" no tiene nada que limpiar).
    Private _staticPoseApplied As Boolean = False

    ''' <summary>True cuando la capa Delta es del combo de poses: sin sesión de clip y con el combo de
    ''' animación en el índice 0 ("(None - static)", o el item transitorio de "enumerando…", que también
    ''' es estático). Hacen falta las dos: la sesión sola no alcanza porque un clip que falló al cargar
    ''' deja el combo mostrando su nombre con la sesión en Nothing.</summary>
    Private Function IsAnimStaticNow() As Boolean
        Return _animSession Is Nothing AndAlso ComboAnim.SelectedIndex <= 0
    End Function

    ''' <summary>Habilita el combo de pose sólo en estático y con poses reales para elegir (con el
    ''' catálogo vacío queda sólo "None", que no es una elección).</summary>
    Private Sub UpdatePoseComboEnabled()
        Dim usable = IsAnimStaticNow() AndAlso ComboPose.Items.Count > 1
        ComboPose.Enabled = usable
        LabelPose.Enabled = usable
        UpdateDeletePoseEnabled()
    End Sub

    Private Sub UpdateDeletePoseEnabled()
        Dim pose As Poses_class = Nothing
        Dim key = TryCast(ComboPose.SelectedItem, String)
        ButtonDeletePose.Enabled = IsAnimStaticNow() AndAlso key IsNot Nothing AndAlso
                                   key <> PoseCatalog.NoneKey AndAlso _poseCatalog IsNot Nothing AndAlso
                                   _poseCatalog.Poses.TryGetValue(key, pose) AndAlso
                                   pose.Source <> Poses_class.Pose_Source_Enum.None
    End Sub

    ''' <summary>(Re)lee el catálogo de poses si cambiaron las rutas (o si <paramref name="force"/>),
    ''' y repuebla el combo conservando la selección. Barato: son unas pocas decenas de XML/JSON
    ''' chicos, así que corre sincrónico (a diferencia del walk de behaviors de la animación).
    ''' <para>LA CLAVE TIENE QUE INCLUIR LOS DIRECTORIOS YA RESUELTOS, no sólo el juego: cortar antes
    ''' de resolverlos (para ahorrar el I/O de <c>ResolveBsExeFromSiblingWm</c> por render) deja, en una
    ''' instalación sin BodySlide configurado, el catálogo pegado en sólo "None" — y como los ÚNICOS
    ''' call sites con <c>force:=True</c> son <c>DropDown</c> y los dos del botón de export (ninguno
    ''' dispara en "cambió la config"), las poses no vuelven a aparecer hasta reiniciar la app.</para>
    ''' <para>El costo del escaneo de carpetas hermanas se ataca memoizándolo en <c>PoseCatalog</c>,
    ''' no dejando de mirar si las rutas cambiaron.</para></summary>
    Private Sub EnsurePoseCatalog(force As Boolean)
        Dim isSse = Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim
        If force Then PoseCatalog.OlvidarEscaneoDeHermanos()
        Dim samDir = PoseCatalog.ResolveSamPosesDir()
        Dim bsDir = PoseCatalog.ResolveBsPosesDir(isSse)
        Dim key = $"{If(isSse, "SSE", "FO4")}|{samDir}|{bsDir}"
        If Not force AndAlso _poseCatalog IsNot Nothing AndAlso key = _poseCatalogKey Then Return
        Try
            Dim cat As New PoseCatalog()
            cat.Load(samDir, bsDir)
            _poseCatalog = cat
            _poseCatalogKey = key
            Logger.LogLazy(Function() $"[POSE-BAR] catalog loaded: {cat.Poses.Count - 1} poses (+None) sam='{samDir}' bs='{bsDir}'")
        Catch ex As Exception
            Logger.LogLazy(Function() $"[POSE-BAR] catalog load failed: {ex.GetType().Name}: {ex.Message}")
            Return
        End Try
        ' Si la pose que estaba puesta desapareció del disco, el combo cae a "None": hay que limpiar
        ' también la capa Delta, o el render seguiría mostrando una pose que el combo ya no nombra.
        If Not PopulatePoseCombo() AndAlso _staticPoseApplied Then ApplyStaticPose(Nothing)
        UpdateDeletePoseEnabled()
    End Sub

    ''' <summary>Puebla el combo: "None" primero y el resto alfabético. WM ordena TODO alfabéticamente
    ''' (Relee_Poses) y la identidad cae donde caiga; acá va primera para que el índice 0 sea siempre
    ''' "sin pose", igual que "(None - static)" en el combo de clips. Conserva la selección por clave;
    ''' devuelve False si esa clave ya no existe (la selección quedó en "None").</summary>
    Private Function PopulatePoseCombo() As Boolean
        Dim wanted As New List(Of String) From {PoseCatalog.NoneKey}
        If _poseCatalog IsNot Nothing Then
            wanted.AddRange(_poseCatalog.Poses.Keys.Where(Function(k) k <> PoseCatalog.NoneKey))
        End If
        ' Sin cambios en las claves no se toca el combo: el relee del DropDown ocurre con la lista YA
        ' desplegada, y un Clear/Add ahí adentro la parpadea sin necesidad.
        If ComboPose.Items.Count = wanted.Count Then
            Dim same = True
            For i = 0 To wanted.Count - 1
                If Not String.Equals(TryCast(ComboPose.Items(i), String), wanted(i), StringComparison.Ordinal) Then same = False : Exit For
            Next
            If same Then Return True
        End If

        Dim previous = TryCast(ComboPose.SelectedItem, String)
        _poseSuppress = True
        ComboPose.BeginUpdate()
        ComboPose.Items.Clear()
        ComboPose.Items.AddRange(wanted.Cast(Of Object).ToArray())
        Dim idx = If(previous Is Nothing, 0, ComboPose.Items.IndexOf(previous))
        ComboPose.SelectedIndex = If(idx >= 0, idx, 0)
        ComboPose.EndUpdate()
        _poseSuppress = False
        Return idx >= 0
    End Function

    ''' <summary>Lleva el combo a "None" SIN tocar el render (el caller decide qué pasa con la capa
    ''' Delta: un refresh de NPC la reconstruye, un clip la sobreescribe).</summary>
    Private Sub ResetPoseComboToNone()
        _poseSuppress = True
        If ComboPose.Items.Count > 0 Then ComboPose.SelectedIndex = 0
        _poseSuppress = False
        _staticPoseApplied = False
    End Sub

    ''' <summary>Apaga la pose estática porque entra una animación: combo a "None" y, si había una
    ''' pose realmente puesta, se limpia la capa Delta. Si el clip carga bien su frame 0 la pisa
    ''' igual; la limpieza es para el caso en que NO cargue.</summary>
    Private Sub ClearStaticPoseForAnimation()
        Dim hadPose = _staticPoseApplied
        ResetPoseComboToNone()
        If hadPose Then ApplyStaticPose(Nothing)
    End Sub

    ''' <summary>Refresca el catálogo al abrir el combo, así una pose recién guardada por Wardrobe
    ''' Manager (o un exe de BodySlide recién elegido en Edit Body) aparece sin reiniciar la app.
    ''' Mismo gesto que <c>ComboAnim_DropDown</c>.</summary>
    Private Sub ComboPose_DropDown(sender As Object, e As EventArgs) Handles ComboPose.DropDown
        EnsurePoseCatalog(True)
    End Sub

    Private Sub ComboPose_SelectedIndexChanged(sender As Object, e As EventArgs) Handles ComboPose.SelectedIndexChanged
        UpdateDeletePoseEnabled()
        If _poseSuppress Then Return
        ' Con un clip activo la capa Delta no es del combo. No debería poder pasar (el combo está
        ' deshabilitado), pero un cambio por código sin suppress no puede pisar la animación.
        If Not IsAnimStaticNow() Then Return
        Dim pose As Poses_class = Nothing
        Dim key = TryCast(ComboPose.SelectedItem, String)
        If key IsNot Nothing AndAlso key <> PoseCatalog.NoneKey AndAlso _poseCatalog IsNot Nothing Then
            _poseCatalog.Poses.TryGetValue(key, pose)
        End If
        ApplyStaticPose(pose)
    End Sub

    Private Sub ButtonDeletePose_Click(sender As Object, e As EventArgs) Handles ButtonDeletePose.Click
        Dim key = TryCast(ComboPose.SelectedItem, String)
        Dim pose As Poses_class = Nothing
        If key Is Nothing OrElse key = PoseCatalog.NoneKey OrElse _poseCatalog Is Nothing OrElse
           Not _poseCatalog.Poses.TryGetValue(key, pose) OrElse pose Is Nothing Then Return

        If MessageBox.Show(Me, $"Are you sure you want to delete pose {pose.Name}?", "Delete pose",
                           MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                           MessageBoxDefaultButton.Button2) <> DialogResult.Yes Then Return
        Try
            _poseCatalog.DeletePose(pose)
            EnsurePoseCatalog(True)
            UpdatePoseComboEnabled()
            Logger.LogLazy(Function() $"[POSE-BAR] deleted pose='{pose.Name}' source={pose.Source} file='{pose.Filename}'")
        Catch ex As Exception
            Logger.LogLazy(Function() $"[POSE-BAR] delete FAILED pose='{pose.Name}': {ex}")
            MessageBox.Show(Me, "Error deleting the pose: " & ex.Message, "Delete pose",
                            MessageBoxButtons.OK, MessageBoxIcon.Error)
        End Try
    End Sub

    ' ── Export pose (frame de la animación → XML de poses de Wardrobe Manager) ────────────────────
    ' Puerto del path de guardado de WM (HkxPoseImport_Form.OkClicked + Wardrobe_Manager_Form.
    ' SaveImportedHkxPoseXml), SIN el export SAM. Reusa la MISMA sesión que ya está reproduciendo:
    ' HkxPoseImportSession.BuildPose devuelve exactamente el Poses_class que WM guarda, así que el
    ' archivo que sale es indistinguible del que escribe WM.
    ' La pose es un DELTA contra el rig VIVO del NPC renderizado. Para un NPC humano ese rig es el
    ' mismo que usa WM (nombres de hueso de FO4/SSE) ⇒ el archivo es intercambiable. Para un rig no
    ' humano (SuperMutant, robot, Behemoth) los nombres son otros y la pose no significará nada en el
    ' preview de WM: se exporta igual (es dato honesto del clip), pero queda dicho en el log.

    ''' <summary>El botón vive con la animación PAUSADA: hace falta una sesión de clip cargada (hay
    ''' frames que exportar) y que el player NO esté reproduciendo (el frame del slider es el que se
    ''' va a exportar, y durante el play cambia solo).</summary>
    Private Sub UpdateExportPoseEnabled()
        ButtonExportPose.Enabled = _animSession IsNot Nothing AndAlso Not IsAnimPlayingNow() AndAlso
                                   _renderHost IsNot Nothing AndAlso _renderHost.LastSkeletonInstance IsNot Nothing
    End Sub

    ''' <summary>Clip seleccionado en el combo (Nothing en "(None - static)"). Mismo cálculo que
    ''' ButtonSelectAnim_Click.</summary>
    Private Function CurrentAnimClip() As ResolvedAnimationClip
        If _animComboClips Is Nothing OrElse ComboAnim.SelectedIndex <= 0 Then Return Nothing
        Dim i = ComboAnim.SelectedIndex - 1
        If i < 0 OrElse i >= _animComboClips.Count Then Return Nothing
        Return _animComboClips(i)
    End Function

    ''' <summary>Nombre sugerido: el del clip (sin los adornos del combo: roles, "1st-person") más el
    ''' frame, que es lo que distingue una exportación de otra del mismo clip.</summary>
    Private Function SuggestedExportPoseName(frame As Integer) As String
        Dim clip = CurrentAnimClip()
        Dim nm = If(clip Is Nothing, "", If(String.IsNullOrWhiteSpace(clip.ClipName),
                                            IO.Path.GetFileNameWithoutExtension(clip.AnimationFile), clip.ClipName))
        If String.IsNullOrWhiteSpace(nm) Then nm = "Imported HKX Pose"
        ' ⛔ El sufijo de variante entra en el nombre: dos variantes del MISMO .hkx exportadas al mismo
        ' frame proponian el MISMO nombre, y el XML de poses es COMPARTIDO con Wardrobe Manager ⇒ el prompt
        ' de conflicto ofrecia pisar la anterior y las dos quedaban indistinguibles en el archivo.
        ' Se limpian los caracteres que no sobreviven a un nombre de pose (la flecha y el punto medio).
        ' the mirrored entry keeps its words without the parentheses the name adds around the suffix
        Dim rotulo = If(clip Is Nothing OrElse clip.Generador Is Nothing, "", BehaviorClipEnumerator.RotuloDeEspejos(clip.Generador.CuantosEspejos))
        Dim v = If(clip Is Nothing, "", clip.VarianteSufijo).Replace(" · ", " ").Replace("◀", "rev").Replace("↔", "pp")
        If rotulo <> "" Then v = v.Replace(rotulo, rotulo.Trim("("c, ")"c))
        v = v.Trim()
        Return If(v = "", $"{nm}_f{frame}", $"{nm} ({v})_f{frame}")
    End Function

    Private Sub ButtonExportPose_Click(sender As Object, e As EventArgs) Handles ButtonExportPose.Click
        If _animSession Is Nothing OrElse IsAnimPlayingNow() Then Return

        ' Destino: el MISMO archivo de WM, <BodySlide>\PoseData\WardrobeManagerPoses.xml.
        Dim isSse = Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim
        Dim poseDir = PoseCatalog.ResolveBsPosesDir(isSse)
        If String.IsNullOrEmpty(poseDir) Then
            MsgBox("No BodySlide installation is configured for this game, so there is nowhere to write the pose." & Environment.NewLine &
                   "Pick the BodySlide/OutfitStudio executable in Edit Body → BodySlide (""Set BS exe…"") and try again.",
                   MsgBoxStyle.Exclamation, "Export pose")
            Return
        End If
        Dim outPath = IO.Path.Combine(poseDir, PoseCatalog.WmPosesFileName)

        Dim frame = Math.Max(0, CInt(Math.Round(SliderAnimFrame.Value)))
        Dim poseName = InputBox("Pose name", "Export pose", SuggestedExportPoseName(frame))
        If poseName Is Nothing Then Return
        poseName = poseName.Trim()
        If poseName = "" Then Return   ' Cancel, o nombre vacío = no exportar (WM rechaza el vacío igual)

        Try
            ' Mismo gesto que el OK del importador de WM: BuildPose del frame + los huesos del HKX que
            ' el esqueleto vivo NO tiene (BuildUnboundBoneWmData), que sólo se agregan al GUARDAR.
            Dim result = _animSession.BuildPose(frame, poseName, collectDiagnostics:=True)
            If result Is Nothing OrElse result.Pose Is Nothing OrElse result.ImportedBoneCount = 0 Then
                MsgBox("The animation frame did not match any bone of the rendered skeleton — nothing to export.",
                       MsgBoxStyle.Critical, "Export pose")
                Return
            End If
            Dim extra = _animSession.BuildUnboundBoneWmData(frame)
            If extra IsNot Nothing Then
                For Each kv In extra
                    If Not result.Pose.Transforms.ContainsKey(kv.Key) Then result.Pose.Transforms.Add(kv.Key, kv.Value)
                Next
            End If

            ' Conflicto de nombre contra el catálogo FRESCO (WM pudo haber escrito mientras tanto),
            ' con las mismas dos reglas de WM: otro archivo ⇒ error; mismo archivo ⇒ confirmar pisada.
            EnsurePoseCatalog(True)
            If _poseCatalog IsNot Nothing Then
                Dim existingKey As String = Nothing
                Dim existing = _poseCatalog.FindByName(poseName, existingKey)
                If existing IsNot Nothing Then
                    If Not String.Equals(If(existing.Filename, ""), outPath, StringComparison.OrdinalIgnoreCase) Then
                        MsgBox($"Pose {poseName} already exists in another file:" & Environment.NewLine & If(existing.Filename, "<unknown>"),
                               MsgBoxStyle.Critical, "Export pose")
                        Return
                    End If
                    If MsgBox($"Pose {poseName} already exists. Do you want to overwrite it?",
                              MsgBoxStyle.YesNo, "Export pose") = MsgBoxResult.No Then Return
                End If
            End If

            ' El catálogo puede seguir en Nothing si su lectura falló; escribir no depende de él (sólo
            ' registra la pose recién escrita), así que un catálogo vacío sirve igual.
            If _poseCatalog Is Nothing Then _poseCatalog = New PoseCatalog()
            _poseCatalog.WriteWmPoseXml(outPath, result.Pose)
            ' .Where(...).Count() y no .Count(lambda): Dictionary.Count es una PROPIEDAD que tapa la
            ' extensión de LINQ y el compilador la lee como indexación.
            Dim written = result.Pose.Transforms.Where(Function(t) Not t.Value.Isidentity).Count()
            Dim clipFile = If(CurrentAnimClip()?.AnimationFile, "")
            Logger.LogLazy(Function() $"[POSE-BAR] export pose='{poseName}' frame={frame} clip='{clipFile}' bones={written} (live={result.ImportedBoneCount}, unbound={If(extra Is Nothing, 0, extra.Count)}) skel='{result.SkeletonName}' -> '{outPath}'")

            ' Recargar el catálogo del disco para que la pose recién escrita quede en el combo (que
            ' está deshabilitado ahora — hay un clip activo — pero la va a mostrar al volver a estático).
            EnsurePoseCatalog(True)
            MsgBox($"Pose ""{poseName}"" exported ({written} bones, frame {frame})." & Environment.NewLine & outPath,
                   MsgBoxStyle.Information, "Export pose")
        Catch ex As Exception
            Logger.LogLazy(Function() $"[POSE-BAR] export FAILED pose='{poseName}' frame={frame}: {ex}")
            MsgBox("Error exporting the pose: " & ex.Message, MsgBoxStyle.Critical, "Export pose")
        End Try
    End Sub

    ''' <summary>Aplica (o limpia, con <c>Nothing</c>) la pose estática y re-renderiza sólo la POSE.
    ''' <c>PlayingAnimation</c> queda en False: esto es un cambio puntual, no un playback — el control
    ''' re-encuadra como en cualquier otro cambio de pose (toggle de body weight, FMRS, etc.).</summary>
    Private Sub ApplyStaticPose(pose As Poses_class)
        If _renderHost Is Nothing OrElse _renderHost.LastSkeletonInstance Is Nothing OrElse
           _renderHost.LastRenderData Is Nothing OrElse _renderHost.PreviewCtl Is Nothing Then
            _staticPoseApplied = False
            Return
        End If
        Try
            ApplyPoseToLiveSkeletons(pose)
            _renderHost.PreviewCtl.Intent.MarkDirty(RenderDirtyFlags.Pose, _renderHost.LastRenderData.Shapes)
            _renderHost.PreviewCtl.InvalidateRender()
            _staticPoseApplied = pose IsNot Nothing AndAlso pose.Transforms IsNot Nothing AndAlso pose.Transforms.Count > 0
            Logger.LogLazy(Function() $"[POSE-BAR] apply pose='{If(pose Is Nothing, "(none)", pose.ToString())}' bones={If(pose?.Transforms Is Nothing, 0, pose.Transforms.Count)}")
        Catch ex As Exception
            Logger.LogLazy(Function() $"[POSE-BAR] ApplyStaticPose FAILED: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}")
        End Try
    End Sub

    ' El slider tiny (TinySliderTextBox) muestra el frame inline y es el único control de frame (scrub).
    Private Sub SliderAnimFrame_ValueChanged(sender As Object, e As EventArgs) Handles SliderAnimFrame.ValueChanged
        If _animSuppress Then Return
        ApplyAnimFrame(CInt(Math.Round(SliderAnimFrame.Value)))
    End Sub

    Private Sub ButtonAnimPlay_Click(sender As Object, e As EventArgs) Handles ButtonAnimPlay.Click
        If IsAnimPlayingNow() Then
            StopAnimPlayback()
        ElseIf _animPlayer IsNot Nothing AndAlso SliderAnimFrame.Maximum > SliderAnimFrame.Minimum Then
            SetPlayingAnimation(True)
            SetEditorBarEnabledForPlayback(True)   ' deshabilita la barra de botones del editor hasta el Stop
            ' Durante el playback el slider es solo indicador de progreso (OnAnimPlaybackFrame le sigue
            ' seteando .Value por código): se bloquea el scrub manual y se re-habilita en StopAnimPlayback.
            SliderAnimFrame.Enabled = False
            ' ⛔ SignedFpsFromNumeric, NO Math.Max: el Max tiraba el SIGNO que ApplyAnimPlaybackInterval y
            ' NumericAnimFrameMs_ValueChanged si conservaban, asi que apretar Play reproducia hacia ADELANTE
            ' un clip autorado para ir al reves. Medido: 108 clips con playbackSpeed negativo en los dos
            ' juegos, y Bethesda lo usa como idioma (RifleIdle...ShuffleBackward apunta a ...ShuffleForward
            ' con speed -1: no autoran la animacion hacia atras, reproducen la de adelante en reversa).
            Dim fps = SignedFpsFromNumeric()
            _animPlayer.TargetFps = fps
            _animPlayer.Start(CInt(Math.Round(SliderAnimFrame.Value)))
            _animPlayer.BeginIdlePlayback(AddressOf OnAnimPlaybackFrame)
            ButtonAnimPlay.Text = "⏸"
            UpdateExportPoseEnabled()   ' reproduciendo NO se exporta: el frame del slider cambia solo
        End If
    End Sub

    Private Sub StopAnimPlayback()
        _animPlayer?.EndIdlePlayback()
        _animPlayer?.Stop()
        ' Stop/pausa → PlayingAnimation=False (igual que WM): reactiva el RenderTimer para rotar/zoom.
        SetPlayingAnimation(False)
        ' Restaura la barra de botones del editor (no-op si no hubo Play previo, vía el guard).
        SetEditorBarEnabledForPlayback(False)
        ' Re-habilita el scrub del slider si hay clip cargado (lo deshabilitó el Play). Los callers que
        ' descartan el clip (RefreshAnimBarForCurrentNpc / ResetAnimToTPose) lo re-deshabilitan luego.
        If SliderAnimFrame IsNot Nothing Then SliderAnimFrame.Enabled = SliderAnimFrame.Maximum > SliderAnimFrame.Minimum
        If ButtonAnimPlay IsNot Nothing Then ButtonAnimPlay.Text = "▶"
        If _animOverBudget Then NumericAnimFrameMs.ForeColor = SystemColors.ControlText : _animOverBudget = False
        ' Pausa con clip cargado = el estado en el que SÍ se exporta (los callers que además descartan
        ' el clip lo vuelven a apagar después, vía ResetAnimToTPose / RefreshAnimBarForCurrentNpc).
        UpdateExportPoseEnabled()
    End Sub

    ''' <summary>Callback del loop Application.Idle del player (hilo UI, igual que el viejo Tick).
    ''' Recibe el frame ya elegido por reloj real (el player ya dedup-ea por _lastShownFrame);
    ''' actualiza el slider, mide el render y aplica. Reemplaza al viejo AnimPlayTimer_Tick.</summary>
    Private Sub OnAnimPlaybackFrame(frame As Integer)
        If _animPlayer Is Nothing OrElse SliderAnimFrame.Maximum <= SliderAnimFrame.Minimum Then StopAnimPlayback() : Return
        _animSuppress = True : SliderAnimFrame.Value = frame : _animSuppress = False

        ' Medir el render del frame (InvalidateRender es síncrono) y, si excede el target (ms/frame =
        ' 1000/FPS), pintar el numeric en rojo: el playback no llega al target y salta frames.
        Dim budgetMs = Math.Max(1, CInt(Math.Round(1000.0 / Math.Max(1.0, CDbl(NumericAnimFrameMs.Value)))))
        Dim sw = System.Diagnostics.Stopwatch.StartNew()
        ApplyAnimFrame(frame)
        sw.Stop()
        If sw.ElapsedMilliseconds > budgetMs Then
            If Not _animOverBudget Then NumericAnimFrameMs.ForeColor = Color.Red : _animOverBudget = True
        Else
            If _animOverBudget Then NumericAnimFrameMs.ForeColor = SystemColors.ControlText : _animOverBudget = False
        End If
    End Sub

    ' (los nombres de los tipos de HDPT PNAM que la region de arriba declara)
#End Region


    Public Sub New(pluginManager As PluginManager,
                   dataPath As String,
                   Optional autoGenPluginsCache As List(Of SaveEsp_Form.ExistingPlugin) = Nothing,
                   Optional sidecars As Dictionary(Of String, BssliderSidecar.SidecarFile) = Nothing)
        ' Context + resolvers created BEFORE InitializeComponent: the Designer sets control state
        ' during InitializeComponent (e.g. CheckBox.Checked), firing CheckedChanged handlers —
        ' CategoryFilter_CheckedChanged → PopulateNPCTree reads _ctx.NpcCache, so the context must
        ' already exist. The Func delegates below are lazy (not invoked here); _appliedPresets and
        ' _lvlnDataCache are field initializers (already set before the ctor body runs).
        _pluginManager = pluginManager
        ' ⛔ LAS FOTOS Y LA SEDE, ANTES DEL CONTEXTO. El contexto recibe la sede por constructor (ver
        ' NpcRenderContext.HeadParts), así que tiene que existir antes. Las otras cinco fotos siguen
        ' armándose más abajo, donde estaban, porque sus resolvedores se cablean por campo.
        _fotosHdpt = New FotosDeBorrador(Of Canon.IHdpt)(Function(v) Canon.CanonInterpretacion.Copia(v))
        _fotosTxst = New FotosDeBorrador(Of Canon.ITxst)(Function(v) Canon.CanonInterpretacion.Copia(v))
        _fotosFlst = New FotosDeBorrador(Of Canon.IFlst)(Function(v) Canon.CanonInterpretacion.Copia(v))
        ' Por la FOTO y no el árbol vivo: el render corre en Task.Run y recorrer un árbol que el hilo de
        ' UI muta tira y cae en un catch mudo. Misma razón que ARMO/ARMA/MSWP, y acá vale igual porque
        ' de esta sede lee también el bake. `ConBorradores` TIRA si alguno viniera Nothing.
        _resHeadParts = ResolucionDeHeadParts.ConBorradores(pluginManager,
                                                            AddressOf _fotosHdpt.ParaRender,
                                                            AddressOf _fotosTxst.ParaRender,
                                                            AddressOf _fotosFlst.ParaRender)
        _ctx = New NpcRenderContext(pluginManager, _resHeadParts)
        UniversoDeLaCarga.PonerDuenoActual(_duenoDelUniverso)   ' F1-H7 (Debug; a Conditional call, gone in Release)
        ' El armador del panel de detalle. Vive afuera de MainForm porque es el único lugar de la app
        ' que enumera el record NPC_ entero, y así lo puede construir un arnés contra el corpus para
        ' afirmar su cobertura — ver RecordDetailsTree.Cobertura y Tools/DetalleDelRecordGate.
        ' ⛔ Con el MISMO resolvedor de hoja que el resto de la app (punto 11): la hoja en pantalla solo para
        ' el NPC en pantalla. `AddressOf` es perezoso: no toca `_renderHost` hasta que se construye un arbol.
        ' ⛔ R7 (ronda 2): y con la MISMA sombra del terminal que la base del dibujo.
        _detailsTree = New RecordDetailsTree(pluginManager, _ctx, AddressOf HojaDeListaParaElPanel, AddressOf SombraDelTerminal)
        ' Draft-aware resolution: let the parse path (GetParsedArmo/GetParsedArma) "see" unsaved in-memory
        ' ARMO/ARMA drafts so the preview renders them and the candidate lists can resolve their ARMA children.
        ' Same injection contract as the OutfitResolver leveled-list resolver — the resolver returns Nothing for
        ' a non-draft FormID (real-record path runs) and a freshly-synthesized *_Data for a draft (never cached).
        ' El borrador YA ES la vista canónica (ArmoDraft.Record As Canon.IArmo): no hace falta
        ' sintetizar nada, se devuelve directo.
        ' ⛔ LA FOTO, NO EL ARBOL VIVO, y para LAS TRES: `ArmoEfectivo` recorre el arbol entero para
        ' materializar mientras el hilo de UI lo muta en cada commit del editor, asi que enumerar lo que
        ' otro hilo modifica tira y cae en el catch mudo del preview. ARMO ya tenia foto; ARMA y MSWP
        ' servian el arbol VIVO -o sea la MISMA carrera, sin la foto-. Ver `FotosDeBorrador`.
        ' El fallback al borrador VIVO se fija ACA, una sola vez: asi `ParaRender` tiene la misma forma
        ' que el resolvedor y se cablea directo, sin un envoltorio que pueda diferir del que corre.
        ' ⛔ Los tres primeros clonan con el MISMO `Copia` que la clase usaba adentro: conducta byte a byte.
        ' ⛔ Sin delegado al arbol VIVO: la foto es el registro autoritativo para el fondo, y el
        ' fallback que enumeraba la lista viva desde `Task.Run` era la ultima carrera del carril.
        _fotosArmo = New FotosDeBorrador(Of Canon.IArmo)(Function(v) Canon.CanonInterpretacion.Copia(v))
        _fotosArma = New FotosDeBorrador(Of Canon.IArma)(Function(v) Canon.CanonInterpretacion.Copia(v))
        _fotosMswp = New FotosDeBorrador(Of Canon.IMswp)(Function(v) Canon.CanonInterpretacion.Copia(v))
        ' ⛔ El de ATUENDO clona con `Clone()`, que desde la Ola B copia PROFUNDO los picks y sale alineado
        ' por construcción: el borrador de atuendo lleva las realizaciones FUERA del record, así que
        ' fotografiar sólo el record lo dejaría a medias.
        _fotosOtft = New FotosDeBorrador(Of OutfitDraft)(Function(d) d.Clone())
        ' ⛔ Y la QUINTA, para las listas por nivel. Verificado antes de agregarla —la lección de la foto de
        ' atuendo—: `LeveledListDraft` NO lleva estado fuera del record (Record + identidad + banderas),
        ' así que acá el record SÍ es el borrador entero y el clonador por defecto alcanza. El predicado
        ' `IsLeveledItem` y el resolvedor de vistas los recorre el hilo de fondo desde `Task.Run`.
        _fotosLvli = New FotosDeBorrador(Of Canon.ILvli)()
        _ctx.ArmoDraftResolver = AddressOf ArmoDraftParaRender
        ' El gate sobre la vista que el llamador ya abrio: `KWDA` es heredado, asi que resolverlo de
        ' nuevo por FormID podia dar OTRA respuesta que la del dibujo. Al lado se cableaba tambien
        ' `_ctx.ArmoIsPowerArmor` -la variante por FormID- y NADIE la leia: el unico consumidor del
        ' contexto es `EquipCtx`, que usa esta. El colector, que si pregunta por FormID, lo recibe por
        ' CONSTRUCTOR (abajo), no por el contexto.
        _ctx.ArmoIsPowerArmorDeVista = Function(fid, vista) IsPowerArmorArmoData(vista, ArmorTypePowerKeywordFid())
        _ctx.RaceIsPowerArmor = AddressOf RaceIsPowerArmor
        _ctx.ArmaDraftResolver = AddressOf _fotosArma.ParaRender
        _ctx.MswpDraftResolver = AddressOf BuildMswpDataFromDraft
        _materialResolver = New NpcMaterialResolver(_ctx, AddressOf AplicarOverlayDeDibujo, _appliedPresets,
                                                    AddressOf SombraDelTerminal)
        _stateResolver = New NpcStateResolver(_ctx, _materialResolver, _appliedPresets, _lvlnDataCache,
                                              Function() CurrentGenderFilter, AddressOf ResolveLmSkinTemplate)
        _morphPoseResolver = New NpcMorphPoseResolver(_ctx, AddressOf AplicarOverlayDeDibujo, Function() _renderHost, _appliedPresets,
                                                      AddressOf ResolveOverlayTemplate, AddressOf TryGetNpcRecordOverride)
        _faceTintResolver = New NpcFaceTintResolver(_ctx, _materialResolver, Function() _renderHost, _appliedPresets,
                                                    AddressOf ResolveLmSkinTemplate)
        _mountingResolver = New NpcMountingResolver(_ctx)
        _meshCollector = New NpcMeshCollector(_ctx, _materialResolver, _stateResolver,
                                              AddressOf ArmoIsPowerArmor, AddressOf RaceIsPowerArmor)
        _skinLivePreview = New NpcSkinLivePreview(_ctx, _materialResolver, _meshCollector, _faceTintResolver,
                                                 Function() _renderHost, _appliedPresets,
                                                 AddressOf ResolveLmSkinTemplate, Function() _previewRequestVersion)
        InitializeComponent()
        _dataPath = If(dataPath, "")
        ' Preflight_Form already filled FilesDictionary. Mark the gate as completed so the two
        ' EnsureAssetDictionaryAsync call sites don't re-trigger Fill_DictionaryAsync (which clears
        ' the Dictionary as its first step, so a re-trigger would wipe the work the preflight did).
        _assetDictionaryLoadTask = Task.CompletedTask
        ' Cache of NPC_Manager auto-generated plugins, optionally pre-populated by Preflight.
        ' If passed, the first Save ESP dialog opens instantly without re-scanning Data\.
        ' If Nothing, the cache lazy-fills on first ScanForAutoGeneratedPlugins call.
        _autoGenPluginsCache = autoGenPluginsCache
        ' Sidecar hydration: seed _appliedPresets with BodyMorphs + SkinTemplate entries from
        ' the user's plugins' .bssliders files. NPCs without a sidecar entry are unaffected;
        ' the Has* flags on the synthesized presets stay False so vanilla fields (HeadParts,
        ' tints, weights, MRSV, FMRI/FMRS, MSDK/MSDV) are preserved from the raw record.
        HydrateAppliedPresetsFromSidecars(sidecars)
        ' Snapshot WHICH NPCs woke up with F4SE data persisted on disk (sidecar row → BodyGen .ini →
        ' VMAD apply-script): before this point _appliedPresets is empty, so after hydration its keys
        ' are exactly the sidecar-backed set. "Reset (discard changes)" consults it to keep such NPCs
        ' dirty so the next Save prunes their disk state (WYSIWYG routing);
        ' ApplyPostSaveReadback keeps it current as saves add/remove sidecar rows.
        For Each hydratedFid In _appliedPresets.Keys
            _sidecarBackedNpcs.Add(hydratedFid)
        Next
        ComboBoxPreviewMode.SelectedIndex = 0
        ComboBoxGender.SelectedIndex = 0
        ' pre-S7 paso 6c (P-NIVEL): the bar shows the session's «List level» (Config_App); the handler sees the same value and does nothing
        NumericListLevel.Value = Math.Min(NumericListLevel.Maximum, Math.Max(NumericListLevel.Minimum, CDec(NpcStateResolver.NivelDeLaSesion)))
        _nivelDeListaListo = True
    End Sub

    ''' <summary>pre-S7 paso 6c: the bar's «List level» shows the session's value; until then (InitializeComponent sets the control's own
    ''' initial value) a ValueChanged is not the user's gesture and must neither change the session's level nor save config.json (measured
    ''' §3l: without this, every start reset the level to 1 and wrote config.json).</summary>
    Private _nivelDeListaListo As Boolean = False

    ''' <summary>NPCs whose F4SE-only edits (BodyMorphs / Skin template / Overlays / SSE co-save fields)
    ''' are persisted on disk — a sidecar row, and with it the BodyGen .ini row and (overlays/skin/
    ''' transforms) the VMAD apply-script in the saved plugin. Seeded in the ctor from the sidecar
    ''' hydration; updated by <see cref="ApplyPostSaveReadback"/> when a Save writes or prunes rows.
    ''' Consumer: <see cref="DescartarCambiosEnMemoriaAsync"/> (Reset) — a reset NPC in this set stays dirty so the
    ''' next Save propagates the revert to disk/game instead of stranding it in the preview.</summary>
    Private ReadOnly _sidecarBackedNpcs As New HashSet(Of UInteger)

    ''' <summary>Seed <see cref="_appliedPresets"/> from the preflight's <c>.bssliders</c> sidecars.
    ''' The merge itself lives in <see cref="BssliderSidecar.HydratePresets"/> so the headless bake
    ''' (<c>--bake-all</c>) starts from the identical overlay state; Edit Body / Load LM / Paste all
    ''' mutate or replace the synthesized preset in-place afterwards, so this is just the start state.</summary>
    Private Sub HydrateAppliedPresetsFromSidecars(sidecars As Dictionary(Of String, BssliderSidecar.SidecarFile))
        BssliderSidecar.HydratePresets(sidecars, _pluginManager, _appliedPresets)
    End Sub

    ''' <summary>Nombre + version, y la version es la MISMA que gobierna el binding (AssemblyVersion), no una
    ''' constante aparte que se pueda desincronizar: asi el numero que el usuario lee en la barra de titulo es
    ''' el que hay que comparar cuando reporta algo. El titulo se REESCRIBE con la seleccion (ver
    ''' RefreshMultiSelectControls), por eso la base vive aca y no en el Designer.</summary>
    Private Shared ReadOnly TituloBase As String = VersionGate.TituloConVersion("FO4 NPC Manager")

    Private Sub MainForm_Load(sender As Object, e As EventArgs) Handles MyBase.Load
        Me.Text = TituloBase
        RotularListLevel()
        SearchDebounceTimer.Interval = 250
        ' Raza EFECTIVA para el BAKE: los caminos de bake resuelven el NPC vía NpcRecordOverlay.
        ' ResolveOverlaidNpcData (crudo + preset LM), que NO ve el NpcRecordOverride del editor. Este hook
        ' le da la raza pisada (Edit NPC → Race) para que FaceTint/FaceGen se horneen con el MISMO catálogo
        ' que el render (state.RaceFormID) — render == bake. CLI/probes no lo setean → no-op.
        NpcRecordOverlay.EffectiveRaceResolver =
            Function(fid As UInteger) As UInteger
                Dim ov = TryGetNpcRecordOverride(fid)
                Return If(ov IsNot Nothing AndAlso ov.RaceFormID.HasValue, ov.RaceFormID.Value, 0UI)
            End Function
        ' Game is NOT re-pinned here anymore — Preflight_Form's selector already set Config_App.Current.Game
        ' (and re-initialized the plugin encoding for it) before this form was constructed. Forcing FO4 here
        ' would silently override an SSE session picked in the preflight.
        ' NOTE: plugin text encoding (InitializeForGame + SetLanguage + ApplyOverrideIni) AND the
        ' Logger init both live in Program.Main, BEFORE the preflight loads any plugin — this
        ' follows a configure → load → edit order. Do NOT re-init either here; that would run
        ' AFTER the preflight already loaded plugins, and would lose every startup-time log.
        ' Rótulos + tooltips de los 10 toggles según el juego pineado en el Preflight: los canales son los
        ' mismos, pero lo que cuelga de cada uno no (FMRS vs node transforms, MWGT vs NAM7, ARMA SCLP vs
        ' sculpt RaceMenu, [U]/[A] vs outfit/accesorios). Ver RenderToggleLabels.
        ApplyRenderToggleLabelsForGame()
        ' Rótulo del botón de lanzar. Va acá y no en el Designer porque depende del juego pineado en el
        ' Preflight y de si el script extender está instalado. Se resuelve UNA vez: ni el juego ni el exe
        ' cambian mientras esta ventana vive (los dos los fija el Preflight ANTES de construirla).
        ApplyLaunchButtonCaptionForGame()
        RestoreMainWindowBounds()
        ' Restore persisted UI toggles BEFORE InitializePreview (Shown handler snapshots
        ' checkbox state into _renderHost.Toggles via RenderToggles.FromMainCheckBoxes).
        CheckBoxRenderGore.Checked = NPC_Config.Current.RenderGore
        ' "Show:" category filters (Section 1 of the tree) are likewise persisted. The CategoryFilter
        ' CheckedChanged handler is wired via Handles, so these assignments may fire PopulateNPCTree before
        ' LoadDataAsync has any data — harmless (it guards on _allNPCs.Count and just rebuilds an empty tree,
        ' which LoadDataAsync repopulates with the now-seeded filter).
        CheckBoxCatUnique.Checked = NPC_Config.Current.ShowCatUnique
        CheckBoxCatGeneric.Checked = NPC_Config.Current.ShowCatGeneric
        CheckBoxCatTemplate.Checked = NPC_Config.Current.ShowCatTemplate
        CheckBoxCatUnused.Checked = NPC_Config.Current.ShowCatUnused
#If DEBUG Then
        AddSseFoldedRenderDebugToggle()   ' PROVISORIO (diagnóstico) — DEBUG ONLY: en Release ni siquiera se crea
        AddHavokPhysicsDebugCombo()       ' DEBUG ONLY (misma ley que el de arriba): en Release ni se crea
#End If
        LoadDataAsync()
    End Sub

    ''' <summary>Restaura posición/tamaño/maximizado guardados en el cierre anterior (NPC_Config
    ''' MainWindow*). Sin config previa (Width = 0) no toca nada: quedan los defaults del Designer
    ''' (CenterScreen + Maximized). El rectángulo guardado se valida contra las pantallas ACTUALES —
    ''' si no intersecta ninguna (monitor desconectado, resolución cambiada) se descarta y se centra,
    ''' porque una ventana en coordenadas de un escritorio inexistente es irrecuperable con el ratón.</summary>
    Private Sub RestoreMainWindowBounds()
        Dim cfg = NPC_Config.Current
        If cfg.MainWindowWidth <= 0 OrElse cfg.MainWindowHeight <= 0 Then
            ' Nunca se guardó geometría: sólo se honra el estado maximizado.
            WindowState = If(cfg.MainWindowMaximized, FormWindowState.Maximized, FormWindowState.Normal)
            Return
        End If

        ' MinimumSize (1024x720) manda: un tamaño guardado menor lo pondría el propio WinForms igual,
        ' pero clampeamos aquí para que el test de visibilidad use el rectángulo REAL.
        Dim w = Math.Max(cfg.MainWindowWidth, MinimumSize.Width)
        Dim h = Math.Max(cfg.MainWindowHeight, MinimumSize.Height)
        Dim rect As New Rectangle(cfg.MainWindowLeft, cfg.MainWindowTop, w, h)

        Dim visible = Screen.AllScreens.Any(Function(s) s.WorkingArea.IntersectsWith(rect))
        If visible Then
            StartPosition = FormStartPosition.Manual
            Bounds = rect
        Else
            ' Rectángulo huérfano: conservamos el TAMAÑO (es preferencia del usuario) y centramos.
            StartPosition = FormStartPosition.CenterScreen
            Size = New Size(w, h)
        End If

        WindowState = If(cfg.MainWindowMaximized, FormWindowState.Maximized, FormWindowState.Normal)
    End Sub

    ''' <summary>Vuelca la geometría de la ventana a NPC_Config. Usa RestoreBounds (el rectángulo
    ''' "normal") y NO Bounds: cerrando maximizada o minimizada, Bounds sería el del monitor entero o
    ''' el de la barra de tareas, y al reabrir + des-maximizar la ventana quedaría con ese tamaño.
    ''' El flush a npc_config.json lo hace el SaveConfig() del propio FormClosing.</summary>
    Private Sub CaptureMainWindowBounds()
        Dim r = If(WindowState = FormWindowState.Normal, Bounds, RestoreBounds)
        ' RestoreBounds puede venir vacío si el form se maximizó sin haber estado nunca en Normal.
        If r.Width > 0 AndAlso r.Height > 0 Then
            NPC_Config.Current.MainWindowLeft = r.Left
            NPC_Config.Current.MainWindowTop = r.Top
            NPC_Config.Current.MainWindowWidth = r.Width
            NPC_Config.Current.MainWindowHeight = r.Height
        End If
        ' Minimizada no es un estado que valga la pena restaurar: se trata como Normal.
        NPC_Config.Current.MainWindowMaximized = (WindowState = FormWindowState.Maximized)
    End Sub

    ''' <summary>PROVISORIO — herramienta de diagnóstico, a ELIMINAR junto con
    ''' <see cref="NPC_Config.SseRenderFoldedPath"/> y <c>NpcFaceTintResolver.ApplySseFacetintFolded</c>.
    ''' Agrega (SOLO en SSE) un checkbox a la toolbar que conmuta el render entre:
    '''   OFF = camino normal (slot 0 complexion + slot 3 detail + slot 6 facetint; el shader hace
    '''         <c>softlight(complexion, facetint) × amplify(detail)</c>, igual que el engine), y
    '''   ON  = camino PLEGADO (lo que el bake escribe: el fold en el slot 0 y los slots 3/6 neutralizados,
    '''         de modo que el shader haga la identidad y muestre el diffuse plegado).
    ''' Si el pliegue es correcto, el TONO DE PIEL debe ser IDÉNTICO en ambos. Re-renderiza al conmutar.
    ''' Se crea por código a propósito (no en el Designer) para que borrarlo sea trivial.</summary>
    Private Sub AddSseFoldedRenderDebugToggle()
        If Config_App.Current Is Nothing OrElse Config_App.Current.Game <> Config_App.Game_Enum.Skyrim Then Return
        Dim cb As New CheckBox With {
            .Name = "CheckBoxSseRenderFolded",
            .Text = "SSE: folded render (debug)",
            .AutoSize = True,
            .Checked = NPC_Config.Current.SseRenderFoldedPath,
            .Margin = New Padding(12, 8, 3, 3)
        }
        AddHandler cb.CheckedChanged,
            Sub()
                ' El propio render marca/desmarca el checkbox (UpdateSseFoldedToggleAvailability) cuando el NPC
                ' pliega a la fuerza. Sin este guard, ese Checked=True re-entraría acá y dispararía OTRA recarga
                ' completa ⇒ bucle infinito de renders. Sólo el click del usuario debe recargar.
                If _suppressFoldToggleEvent Then Return
                NPC_Config.Current.SseRenderFoldedPath = cb.Checked
                ' RECARGA COMPLETA (no RenderFromCurrentSelection): el camino plegado MUTA la textura del complexion
                ' en el diccionario del modelo. Un simple re-render dejaría el plegado "pegado" al destildar. Esto
                ' reconstruye geometría + materiales + tints desde los records ⇒ el toggle es reversible de verdad.
                ReloadCurrentNpcFull()
            End Sub
        _checkBoxSseRenderFolded = cb
        PanelActionsToolbar.Controls.Add(cb)


        ' PROVISORIO (mismo contrato que el checkbox de arriba): SseMeasureFoldParity es <JsonIgnore> (no
        ' persiste — persistirlo fue el bug del compose duplicado para siempre) y NO tenía NINGUNA UI: sólo se
        ' podía encender desde el debugger. Este checkbox lo enciende para la corrida en la que se quiere MEDIR
        ' (duplica el compose: +3,6 s por render a 1024², medido). Al tildar recarga el NPC ⇒ el fold re-corre
        ' y, si el NPC pliega en modo GPU, loguea "[SSE-FOLD] PARITY (sandbox): rmsCPUvsGPU=..." en fo4lib.log.
        Dim cbParity As New CheckBox With {
            .Name = "CheckBoxSseMeasureFoldParity",
            .Text = "SSE: measure fold parity (debug)",
            .AutoSize = True,
            .Checked = NPC_Config.Current.SseMeasureFoldParity,
            .Margin = New Padding(12, 8, 3, 3)
        }
        AddHandler cbParity.CheckedChanged,
            Sub()
                NPC_Config.Current.SseMeasureFoldParity = cbParity.Checked
                ' Recarga completa por la misma razón que el toggle de arriba: el fold mutó texturas del dict,
                ' y además queremos que la medición corra YA (no en algún render futuro).
                ReloadCurrentNpcFull()
            End Sub
        PanelActionsToolbar.Controls.Add(cbParity)
    End Sub

    ''' <summary>
    ''' DEBUG ONLY — combo para conmutar la física Havok de cloth EN VIVO y ver el A/B con y sin ella.
    ''' <para>Se construye EN RUNTIME (no está en el Designer) por la misma razón que los dos toggles de
    ''' fold de arriba: es diagnóstico. La llamada vive dentro de un <c>#If DEBUG</c>, así que en Release
    ''' el control NO EXISTE — no hay que acordarse de ocultarlo.</para>
    ''' <para>⛔ FO4 ÚNICAMENTE, misma lógica que <c>GroupConvFold.Visible = isSse</c> en CharGenOptionsForm:
    ''' Havok Cloth es exclusivo de Fallout 4 (SkyrimSE.exe no declara ni una sola clase <c>hcl</c>, medido
    ''' sobre la reflexión del exe), y un control visible que no mueve nada es un defecto. El gate DURO de
    ''' verdad sigue estando en <c>Config_App.ApplyHavokPhysicsSettings</c> — esto sólo evita ofrecer una
    ''' perilla muerta.</para>
    ''' </summary>
    Private Sub AddHavokPhysicsDebugCombo()
        If Config_App.Current Is Nothing OrElse Config_App.Current.Game <> Config_App.Game_Enum.Fallout4 Then Return

        Dim lbl As New Label With {
            .Name = "LabelHavokPhysicsDebug",
            .Text = "Cloth physics (debug):",
            .AutoSize = True,
            .Margin = New Padding(12, 12, 3, 3)
        }

        Dim cmb As New ComboBox With {
            .Name = "ComboBoxHavokPhysicsDebug",
            .DropDownStyle = ComboBoxStyle.DropDownList,
            .Width = 150,
            .Margin = New Padding(3, 8, 3, 3)
        }
        ' El orden de los ítems ES el valor de `HavokPhysicsMode` (0/1/2). No es coincidencia: el índice se
        ' escribe tal cual en `Setting_HavokPhysicsMode`, que `ApplyHavokPhysicsSettings` castea al enum.
        cmb.Items.AddRange(New Object() {"Off", "Follow only", "Full simulation"})

        ' ⛔ El ÍNDICE INICIAL SE SIEMBRA ANTES DE ENGANCHAR EL HANDLER. Al revés, `SelectedIndex = ...`
        ' dispararía SelectedIndexChanged durante el Load: guardaría la config y forzaría un render con
        ' `_renderHost` todavía en Nothing.
        Dim cfg = Config_App.Current
        ' El techo es la CANTIDAD DE ÍTEMS del combo, no un número suelto: el combo no ofrece los modos
        ' de desarrollo del motor (hoy `MotorCanonico = 3`), así que una config guardada con uno de esos
        ' tiene que caer en el último item ofrecido y no reventar el ComboBox.
        cmb.SelectedIndex = If(cfg.Setting_HavokPhysics,
                               Math.Max(0, Math.Min(cmb.Items.Count - 1, cfg.Setting_HavokPhysicsMode)), 0)

        AddHandler cmb.SelectedIndexChanged,
            Sub()
                Dim idx = cmb.SelectedIndex
                If idx < 0 Then Return
                Dim c = Config_App.Current
                If c Is Nothing Then Return

                ' "Off" = apagar el interruptor. Los otros dos encienden y eligen hasta dónde llega.
                ' Se guarda el MODO aunque sea Off para no perder la elección del usuario al volver a prender.
                c.Setting_HavokPhysics = (idx > 0)
                If idx > 0 Then c.Setting_HavokPhysicsMode = idx
                ' La config es la FUENTE DE VERDAD (el pase de render la vuelca en cada frame). Volcarla
                ' acá también hace que apagar limpie la capa YA — el setter de `Enabled` llama a
                ' ClearAllTouchedSkeletons en la transición True→False — sin esperar a un frame de pose.
                c.ApplyHavokPhysicsSettings()
                Config_App.SaveConfig()

                ' Tirar el estado vivo: al cambiar de modo la próxima pasada RESIEMBRA las partículas desde
                ' `simClothPoses[0]` (`0x1418ED09B`) y reinicia el reloj de la tela. Sin esto el combo
                ' mostraría la tela a medio caer del modo anterior, que no es el A/B que se quiere ver.
                FO4_Base_Library.Havok.Physics.ClothCanonico.ResetAll()

                ' POSE dirty: el paso de física vive en la rama `needsPoseUpdate` del pipeline (Render.vb).
                ' Con Morphs o Textures dirty el combo no movería NADA — medido al escribir esto.
                If _renderHost Is Nothing OrElse _renderHost.LastRenderData Is Nothing Then Return
                _renderHost.PreviewCtl.Intent.MarkDirty(RenderDirtyFlags.Pose, _renderHost.LastRenderData.Shapes)
                _renderHost.PreviewCtl.InvalidateRender()
            End Sub

        PanelActionsToolbar.Controls.Add(lbl)
        PanelActionsToolbar.Controls.Add(cmb)
    End Sub

    ''' <summary>PROVISORIO (con <see cref="AddSseFoldedRenderDebugToggle"/>). Referencia al checkbox para poder
    ''' DESHABILITARLO cuando el NPC actual pliega SÍ O SÍ.</summary>
    Private _checkBoxSseRenderFolded As CheckBox
    Private _suppressFoldToggleEvent As Boolean

    ''' <summary>PROVISORIO. Refleja en el checkbox si el NPC actual PUEDE mostrarse sin plegar. Cuando el NPC
    ''' tiene skee MASKT u overlays de cara, el render pliega OBLIGATORIAMENTE (igual que el bake) — no existe un
    ''' "sin plegar" fiel que mostrar —, así que el checkbox se deshabilita y se marca, para que quede claro que ahí
    ''' el fold no es una elección. En vanilla queda habilitado: ahí sí se puede comparar con y sin pliegue.</summary>
    Friend Sub UpdateSseFoldedToggleAvailability(foldIsMandatory As Boolean)
        Dim cb = _checkBoxSseRenderFolded
        If cb Is Nothing Then Return
        If cb.InvokeRequired Then
            cb.BeginInvoke(Sub() UpdateSseFoldedToggleAvailability(foldIsMandatory))
            Return
        End If
        _suppressFoldToggleEvent = True
        Try
            If foldIsMandatory Then
                cb.Enabled = False
                cb.Checked = True
                cb.Text = "SSE: folded render (forced: this NPC has MASKT/overlays)"
            Else
                cb.Enabled = True
                cb.Checked = NPC_Config.Current.SseRenderFoldedPath
                cb.Text = "SSE: folded render (debug)"
            End If
        Finally
            _suppressFoldToggleEvent = False
        End Try
    End Sub

    ''' <summary>PreviewControl initialization happens in Shown (not Load) — same pattern as
    ''' WM (Wardrobe_Manager_Form.OSPManager_Form_Shown / CreatefromNif_Form.Create_from_Nif_2_Shown).
    ''' This guarantees the Panel container has its final layout dimensions BEFORE the GL control
    ''' is added, so the first ApplyResize calls GL.Viewport with the correct width/height and
    ''' the projection matrix uses the right aspect ratio. Doing this in Load gives the control
    ''' the designer-time size and the first ResetCamera computes distH/distW from a wrong aspect.</summary>
    Private Sub MainForm_Shown(sender As Object, e As EventArgs) Handles MyBase.Shown
        InitializePreview()
    End Sub

    Private Sub InitializePreview()
        ' Remove the LabelStatus "Loading..." placeholder from the preview host (sin afectar la toolbar)
        If LabelStatus IsNot Nothing AndAlso LabelStatus.Parent IsNot Nothing Then
            LabelStatus.Parent.Controls.Remove(LabelStatus)
        End If
        ' GLControl en su panel exclusivo (PanelPreviewHost), fila 3 (Percent 100) del
        ' PanelPreviewLayout (TableLayoutPanel). Las dos toolbars van en las filas 1 y 2 (AutoSize):
        ' cuando PanelActionsToolbar (FlowLayoutPanel, WrapContents) envuelve a una 2da fila, el TLP
        ' fija el ancho de columna antes de medir, así que la fila crece y el render baja sin solapar.
        _previewControl = New PreviewControl() With {.Dock = DockStyle.Fill}
        _previewControl.Intent.EngineActorView = True   ' the NPC view: an actor's 3D (flag 40, s1_re.md 6)
        PanelPreviewHost.Controls.Add(_previewControl)
        _previewControl.ApplyResize(True)

        ' Render-pipeline state lives here, not on MainForm. Constructed once the preview
        ' control exists. The Tick handler stays on MainForm during this phase — the editor
        ' previews (future phase) will create their own NpcRenderHost and own their own Tick
        ' handler local to the editor form.
        _renderHost = New NpcRenderHost(_previewControl) With {
            .AppliedPresets = _appliedPresets,
            .Toggles = RenderToggles.FromMainCheckBoxes(Me)
        }

        ' Ver HookSkinningToggleRefresh: el toggle GPU/CPU de la cámara re-corre la geometría pero NO el face-tint.
        HookSkinningToggleRefresh(_previewControl, _renderHost)
    End Sub

    ''' <summary>Cablea el refresh del face-tint para el toggle GPU/CPU skinning del menu de camara de CUALQUIER
    ''' preview (main, editores y pickers).
    ''' <para>Problema: al togglear, la libreria solo re-corre la GEOMETRIA (skin + morphs, por su MarkDirty
    ''' interno) y NO re-aplica el face-tint ni el fold, asi que el diffuse plegado queda pegado en el
    ''' diccionario de texturas mientras el MaterialData nuevo pierde su estado per-mesh (SkinToneBaked)
    ''' y la cara sale oscura. La libreria levanta SkinningModeToggled justo para que la app
    ''' re-corra SU pipeline, y no lo escuchaba nadie.</para>
    ''' <para>Fix: se re-arma el hook post-upload; cuando el re-render de geometria termina con las texturas
    ''' listas, la libreria lo dispara SYNC y ahi se restaura el pristine y se RE-COMPONE el face-tint sobre el
    ''' MaterialData nuevo, in-place y sin recargar el NIF. Si el refresh liviano no puede (sin pristine), cae a
    ''' una recarga completa de ESE host. Un handler por (control, host).</para></summary>
    Friend Sub HookSkinningToggleRefresh(ctl As PreviewControl, host As NpcRenderHost)
        If ctl Is Nothing OrElse host Is Nothing Then Return
        AddHandler ctl.SkinningModeToggled,
            Sub(sender As PreviewControl)
                If host.LastRenderedState Is Nothing OrElse ctl.Intent Is Nothing Then Return
                Dim capturedVersion = _previewRequestVersion   ' in-place: NO se bumpea (no es una request nueva)
                ctl.Intent.PostTextureUploadAction =
                    Sub(model)
                        UniversoDeLaCarga.Tocado("(lambda en (lambda en MainForm.HookSkinningToggleRefresh MainForm.vb:2959) MainForm.vb:2963)")
                        If host.IsDisposed Then Return
                        ' Si se disparó una request nueva (cambio de NPC en algún host) entretanto, no tocar nada.
                        If capturedVersion <> _previewRequestVersion Then Return
                        If RefreshFaceTintLivePreview(host) Then Return
                        ' No se pudo refrescar in-place (sin estado/pristine) ⇒ recarga completa de ESTE host.
                        Dim st = host.LastRenderedState
                        If st Is Nothing Then Return
                        Dim fid = If(st.ModelSourceFormID <> 0UI, st.ModelSourceFormID, st.FormID)
                        Dim reloadTask = RenderInHostAsync(host, fid)
                    End Sub
            End Sub
    End Sub

    Private Async Sub LoadDataAsync()
        ' Plugins + BA2/BSA archives were loaded by Preflight_Form before MainForm was even
        ' constructed. _pluginManager and FilesDictionary_class are already populated. Here we
        ' just parse the NPC records out of the loaded plugins and populate the tree.
        Try
            ToolStripProgressBar1.Visible = False

            SetStatus("Parsing NPC records...")
            _pendingLoadWarnings.Clear()
            ' F1-H7 (§2.10.8): the load is marked running, on the UI thread, before the Await - the task is the mark (CargaEnCurso):
            ' while it runs PopulateNPCTree reads nothing (it keeps the filter asked for and returns) and every harness seam waits for it.
            _tareaDeCarga = Task.Run(Sub() ParseAllNPCs())
            Await _tareaDeCarga

            ' Los avisos de records que no parsean se acumulan en el worker y se muestran ACA: ya volvimos al
            ' hilo de UI y hay owner, asi que el box es modal de verdad. Ver _pendingLoadWarnings.
            FlushPendingLoadWarnings()

            ' pre-S7 paso 6c (rv-92): the «List level» changed while the load ran and the load read the old one: the row of possible names
            ' is re-armed once, with the last value, before the tree is built (its own repopulation is then the one below)
            If _nivelDeLaFila <> NpcStateResolver.NivelDeLaSesion Then RearmarFilaDeNombresPorNivel()

            ' F1-H7: the tree with the LAST filter asked for (during the load or after it), not an empty one: what the user typed or
            ' ticked while the load ran is not lost.
            PopulateNPCTree(_ultimoFiltroPedido)
            _cargaRepoblada = True

    
            SetStatus($"Loaded {_directlyPlacedNPCFormIDs.Count} placed NPCs + {_finalLVLNFormIDs.Count} leveled lists from {_pluginManager.Plugins.Count} plugins" &
                      If(_tiemposDeCarga = "", "", " — " & _tiemposDeCarga))

            ' Warm the anim-clip cache for the races present in the load order on a background thread, so the
            ' first NPC selection of each race does NOT pay the ~16 s behavior walk on the UI thread. Bounded:
            ' only the DISTINCT race+gender combos actually present, clip METADATA only (no raw anim bytes).
            PreloadAnimRacesInBackground()

        Catch ex As Exception
            SetStatus($"Error: {ex.Message}")
            MessageBox.Show(ex.ToString(), "Load Error", MessageBoxButtons.OK, MessageBoxIcon.Error)
        End Try
    End Sub


    ''' <summary>Avisos de la carga (records que no parsean) juntados por el WORKER y mostrados por el hilo
    ''' de UI despues del Await, con owner.
    ''' <para>NO se muestran donde se producen: `ParseAllNPCs` corre siempre dentro de `Await Task.Run`, y
    ''' `LoadDataAsync` se lanza SIN await desde el ctor, asi que MainForm ya esta visible y bombeando
    ''' mensajes. Un `MessageBox` creado en un hilo del pool y sin owner no es modal respecto de la ventana
    ''' principal: se va atras al primer click y deja la carga colgada, con el worker bloqueado y la UI libre
    ''' para re-entrar a `PopulateNPCTree` -> `RebuildTreeModelCache` sobre los mismos diccionarios.</para></summary>
    ''' <summary>Muestra y vacía los avisos acumulados por el worker. Corre en el hilo de UI y con <c>Me</c>
    ''' como owner, así que el box es modal de verdad.
    ''' <para>Es un MÉTODO y no código pegado dentro de <c>LoadDataAsync</c> porque ese camino corre UNA sola
    ''' vez, en el arranque. Los avisos también los produce <c>BuildNPCClassification</c>, al que se vuelve
    ''' desde el rebuild post-Save y desde el camino frío de <c>PopulateNPCTree</c>. Sin drenar ahí, el caso con
    ''' daño real es concreto: el readback post-save remonta el plugin RECIÉN ESCRITO y, si trae un LVLN que la
    ''' app no puede releer, el aviso nace y muere sin que nadie lo vea — o sea que escribimos algo que no
    ''' podemos volver a leer y nos callamos.</para>
    ''' <para>Sin avisos pendientes no hace nada, así que es seguro llamarlo desde cualquier lado. Si lo llama
    ''' un hilo de fondo se difiere al de UI en vez de abrir un box sin owner (que no sería modal y colgaría
    ''' la carga detrás de la ventana principal).</para></summary>
    Private Sub FlushPendingLoadWarnings()
        If _pendingLoadWarnings.Count = 0 Then Return
        ' Sin handle todavia no se puede ni diferir; los avisos quedan pendientes y los muestra el proximo
        ' drenaje. Perder el aviso seria peor, pero reventar en el arranque tambien.
        If IsDisposed OrElse Not IsHandleCreated Then Return
        If InvokeRequired Then
            BeginInvoke(Sub()
                UniversoDeLaCarga.Tocado("(lambda en MainForm.FlushPendingLoadWarnings MainForm.vb:3040)")
                FlushPendingLoadWarnings()
            End Sub)
            Return
        End If
        Dim texto = String.Join(vbCrLf & vbCrLf, _pendingLoadWarnings)
        _pendingLoadWarnings.Clear()
        MessageBox.Show(Me,
            texto & vbCrLf & vbCrLf & "The rest of the load order loaded normally.",
            "Records skipped", MessageBoxButtons.OK, MessageBoxIcon.Warning)
    End Sub

    Private ReadOnly _pendingLoadWarnings As New List(Of String)

    ''' <summary>The load of the NPC universe (<see cref="CargarElUniversoDeNpcs"/>). In Debug it also counts how many run at once
    ''' (F1-H7, EstadoAbGate [carga-con-ui]: one at a time).</summary>
    Private Sub ParseAllNPCs()
#If DEBUG Then
        Dim n = Threading.Interlocked.Increment(_parseAllNpcsEnCurso)
        Dim m = Threading.Volatile.Read(_parseAllNpcsMaximo)
        While n > m AndAlso Threading.Interlocked.CompareExchange(_parseAllNpcsMaximo, n, m) <> m
            m = Threading.Volatile.Read(_parseAllNpcsMaximo)
        End While
        Try
            ' this execution context (and the tasks it starts: the parse's Parallel.For) is the load's: a reader it calls is not the UI's
            Using UniversoDeLaCarga.EnLaCarga(_duenoDelUniverso)
                ' EstadoAbGate [carga-con-ui]'s control of its box path: the load fails, LoadDataAsync opens «Load Error» and the gate has to
                ' answer it and publish it as a red with its text
                If NpcGateMutant.Activo("carga-falla") Then Throw New InvalidOperationException("mutante carga-falla: la carga falla a proposito")
                CargarElUniversoDeNpcs()
            End Using
        Finally
            Threading.Interlocked.Decrement(_parseAllNpcsEnCurso)
        End Try
#Else
        CargarElUniversoDeNpcs()
#End If
    End Sub

    Private Sub CargarElUniversoDeNpcs()
        _allNPCs.Clear()
        ' Drop any parse/skeleton-byte caches from a prior load order before re-establishing the NPC
        ' universe — they're keyed by FormID/(race,gender) which could collide across plugin sets.
        InvalidateParseCaches()

        ' El parse en bloque llena la cache (_allNPCs / _ctx.NpcCache) que consume el render. Cada NPC_Data
        ' lleva el ARBOL del record, asi que no hay una segunda copia de los campos ni un parser liviano
        ' aparte: lo que se lee una vez es lo que despues se muestra, se hornea y se guarda.
        Dim sw = System.Diagnostics.Stopwatch.StartNew()
        Dim npcRecords = _pluginManager.GetNPCs()
        Dim getNpcsMs = sw.ElapsedMilliseconds
        sw.Restart()
        ' RecordParsers lanza deliberadamente en varios sitios ("fail loud rather than silently corrupt").
        ' Este camino —el que carga TODOS los NPC— tiene que CAPTURAR y REPORTAR cada fallo (ver abajo):
        ' un `Catch` que sólo trague la excepción deja al NPC ausente del árbol sin un solo mensaje.
        Dim parseFailures As New List(Of String)
        Dim parseFailureTotal As Integer = 0
        ' EL ÁRBOL DE CADA NPC SE ARMA EN PARALELO. Cada uno sale de SU record y de nada más: no hay
        ' estado compartido que dependa del orden.
        ' <para>Que armar árboles concurrentemente sea seguro NO es una suposición nueva: es lo que hace
        ' cada bake. `FaceGenBuilder.BuildCharGen` corre dentro del `Parallel.ForEach` por NPC de
        ' `BakeAllRunner`, y ahí adentro llama a `NpcRecordOverlay.GetParsedNpc` (⇒ `RecordParsers.ParseNPC`)
        ' y a `Canon.CanonRecords.Race/Otft/Arma/Armo`. (El bucle que arma la LISTA de objetivos de
        ' `BakeAllRunner` sí es secuencial; el paralelismo relevante es el `Parallel.ForEach` por NPC.)</para>
        ' <para>EL RESULTADO SE DEPOSITA POR ÍNDICE Y SE VUELCA EN ORDEN. `_allNPCs` queda exactamente en
        ' el orden en que vino `GetNPCs()` —el mismo que daba el bucle secuencial—, y los fallos se
        ' reportan también por índice: si se acumularan según termina cada hilo, la lista de las primeras
        ' 20 fallas cambiaría de una corrida a otra.</para>
        Dim cuantos = npcRecords.Count
        If cuantos > 0 Then
            Dim parseados(cuantos - 1) As NPC_Data
            Dim fallos(cuantos - 1) As String
            System.Threading.Tasks.Parallel.For(0, cuantos,
                Sub(i)
                    Dim rec = npcRecords(i)
                    Try
                        parseados(i) = RecordParsers.ParseNPC(rec, _pluginManager)
                    Catch ex As Exception
                        fallos(i) = $"{rec.SourcePluginName}:{rec.Header.FormID:X8} — {ex.GetType().Name}: {ex.Message}"
                    End Try
                End Sub)
            For i = 0 To cuantos - 1
                If fallos(i) IsNot Nothing Then
                    ' Se sigue cargando el resto (un record roto no puede costar la sesión entera), pero se
                    ' cuenta y se nombra. El primer puñado va al log con detalle; el total se reporta al terminar.
                    parseFailureTotal += 1
                    If parseFailures.Count < 20 Then parseFailures.Add(fallos(i))
                Else
                    _allNPCs.Add(parseados(i))
                End If
            Next
        End If
        If parseFailureTotal > 0 Then
            ' EL AVISO NO PUEDE VIVIR SOLO EN EL LOGGER: en Release `Logger.Enabled` está clavado en False
            ' (sólo el CLI prende `Logger.AllowInReleaseBuilds`), así que `LogLazy` sale en su primera línea
            ' y el usuario final no ve nada — el NPC queda ausente del árbol sin un solo mensaje. Un
            ' "fail loud" que sólo grita en Debug no es un fail loud.
            ' El MessageBox espeja el que ya usa el Preflight para los plugins excluidos por master faltante.
            Dim n = parseFailureTotal
            Dim detail = String.Join(vbLf & "    ", parseFailures)
            Logger.LogLazy(Function() $"[LOAD] {n} NPC_ record(s) could not be parsed and are ABSENT from the " &
                                      "list (they would also be absent from any bake):" & vbLf & "    " & detail)
            ' NO se muestra acá: ParseAllNPCs corre SIEMPRE dentro del `Await Task.Run` de `LoadDataAsync`,
            ' o sea en un hilo del pool. Un MessageBox desde ahí no es modal respecto de MainForm (que ya está visible y
            ' bombeando mensajes, porque LoadDataAsync se lanza sin await desde el ctor): el usuario clickea la
            ' ventana principal, el box se va atrás y la carga queda colgada. Se ACUMULA y lo muestra el hilo de
            ' UI después del Await, con owner — igual que el aviso del Save.
            _pendingLoadWarnings.Add(
                $"{n} NPC record(s) could not be parsed and are NOT in the list — they would also be missing " &
                "from any bake." & vbCrLf & "First failures:" & vbCrLf & "  " &
                String.Join(vbCrLf & "  ", parseFailures))
        End If
        Dim parseMs = sw.ElapsedMilliseconds
        sw.Restart()
        ' Resolve inherited FullName for NPCs that inherit BaseData from a template
        ' ⛔ RONDA 12 (rev-32): la cache se siembra con `_allNPCs` ACA, en la carga, y en ningun otro lado.
        SembrarCacheConLaCarga()
        ResolveInheritedFullNames()
        Dim resolveMs = sw.ElapsedMilliseconds
        sw.Restart()
        ' La clave se calcula UNA vez por NPC. Tiene que ser DESPUES de ResolveInheritedFullNames,
        ' que llena `_nombresHeredados` (ya no le escribe el nombre al record): con la clave tomada antes,
        ' todo NPC que hereda el nombre de su plantilla ordenaria por su EditorID en vez de por el nombre.
        _npcSortKeyCache.Clear()
        _npcHeredaAparienciaCache.Clear()
        For Each npc In _allNPCs
            SembrarClaveDeOrden(npc)
        Next
        OrdenarNpcs()
        Dim sortMs = sw.ElapsedMilliseconds
        sw.Restart()
        RebuildTreeModelCache()
        Dim cacheMs = sw.ElapsedMilliseconds
        sw.Stop()
        ' Los cinco tiempos se medían y se TIRABAN: cinco variables asignadas y nunca leídas. Ahora
        ' quedan en el texto de estado, que es lo único que el usuario final ve — el log está
        ' clavado en apagado en Release, así que dejarlos ahí sería no medirlos.
        _tiemposDeCarga = $"{getNpcsMs + parseMs + resolveMs + sortMs + cacheMs} ms " &
                          $"(records {getNpcsMs} · tree {parseMs} · names {resolveMs} · " &
                          $"sort {sortMs} · caches {cacheMs})"
    End Sub

    ''' <summary>Desglose del último <see cref="ParseAllNPCs"/>, para el texto de estado.</summary>
    Private _tiemposDeCarga As String = ""




    ''' <summary>Cuanto tardo el ultimo <see cref="PopulateNPCTree"/>. Va al texto de estado por el mismo
    ''' motivo que los tiempos de carga: en Release el log esta apagado, asi que lo unico que se puede
    ''' medir es lo que se muestra.</summary>
    Private _msUltimoRepoblado As Long = 0

    ''' <summary>⛔⛔ EL NOMBRE HEREDADO (FULL por Base Data), por FormID del heredero. Lo llena
    ''' <see cref="ResolveInheritedFullNames"/> y lo leen la etiqueta, el texto buscable y la clave de orden
    ''' (<see cref="NombreEfectivo"/>).
    ''' <para>⛔ Existe porque ese Sub le ESCRIBIA el nombre heredado al record CACHEADO
    ''' (`npc.Record.Name = resolved`): la instancia que el editor, el panel y el guardado leen como "lo que
    ''' dice el archivo" quedaba con un FULL que el archivo no trae (DECISIONES 14-sep, punto 12).</para></summary>
    Private ReadOnly _nombresHeredados As New Dictionary(Of UInteger, String)()

    ''' <summary>⛔⛔ LOS NOMBRES POSIBLES de un heredero de Base Data cuya cadena atraviesa una lista nivelada, por FormID:
    ''' el FULL de cada fuente de <see cref="NpcTemplateMaterializer.FuentesPosibles"/>, sin repetir por TEXTO y en el
    ''' orden del archivo. Solo hay entrada con DOS o mas nombres: con uno, la fila es la de siempre.
    ''' <para>Decision del usuario (1-oct-2026): sin pantalla el arbol no elige una hoja, muestra el conjunto; y la fila NO
    ''' cambia al publicar el preview. La llenan <see cref="ResolveInheritedFullNames"/> (carga y refresco de la sesion) y,
    ''' para un NPC que cambio de instancia, <see cref="RefrescarSesionTrasCambioDeRecords"/>; nunca la publicacion.</para></summary>
    Private ReadOnly _nombresPosibles As New Dictionary(Of UInteger, List(Of String))()

    ''' <summary>pre-S7 paso 6c (rv-92, r7_rv92_nombres.md): the NPC whose Base Data chain asks a leveled list (the set does not depend on the
    ''' «List level»: a change of the level re-arms the row of these and of no other, <see cref="RearmarFilaDeNombresPorNivel"/>).</summary>
    Private ReadOnly _npcsConListaEnBaseData As New HashSet(Of UInteger)()

    ''' <summary>pre-S7 paso 6c (rv-92): the «List level» the row of possible names was built with (the load reads it on its thread; if the
    ''' level changed while the load ran, the row is re-armed once, with the last value, when the load ends).</summary>
    Private _nivelDeLaFila As Integer = 1

    ''' <summary>pre-S7 paso 6c (rv-92, decision of the user of 5-dic, decisiones_usuario.md:94): what each list of a Base Data chain can
    ''' give FIRST at the session's «List level» - LeveledListLaw.HojasPosibles, the NPC in the depth-first file order - instead of every
    ''' entry of the record. ONE law instance per pass (its memo of sets lives as long as the delegate): the library's seat
    ''' (LeveledListLaw.HojasPosiblesPorLista, rv-83).</summary>
    Private Function HojasDeLaFila(nivel As Integer) As Func(Of UInteger, List(Of UInteger))
        Return LeveledListLaw.HojasPosiblesPorLista(_pluginManager, nivel)
    End Function

    ''' <summary>El nombre que el motor le deja a este NPC: el FULL de la fuente de Base Data si hereda ese
    ''' bucket (`MaterializeBaseData`: si la fuente no trae FULL, el heredero tampoco), si no el propio.
    ''' ⛔ Mira el bit VIVO: un NPC desprendido en la sesion vuelve a mostrar su propio nombre.</summary>
    Friend Function NombreEfectivo(npc As NPC_Data) As String
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return ""
        If NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, NPC_TemplateCategory.BaseData) Then
            Dim heredado As String = Nothing
            If _nombresHeredados.TryGetValue(npc.FormID, heredado) Then Return heredado
        End If
        Return If(npc.Record.Name, "")
    End Function

    ''' <summary>El nombre de la FILA del arbol (etiqueta, texto buscable y clave de orden): los nombres posibles unidos
    ''' por " | " si el NPC tiene mas de uno (<see cref="_nombresPosibles"/>), si no <see cref="NombreEfectivo"/>. Los
    ''' mensajes de una operacion (estado, avisos, progreso del bake) siguen con <see cref="NombreEfectivo"/>: nombran la
    ''' hoja con la que esa operacion trabaja.
    ''' <para>⛔ Mira el bit VIVO, como <see cref="NombreEfectivo"/>: un NPC desprendido en la sesion vuelve a su nombre.</para></summary>
    Friend Function NombreDeLaFila(npc As NPC_Data) As String
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return ""
        If NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, NPC_TemplateCategory.BaseData) Then
            Dim posibles As List(Of String) = Nothing
            If _nombresPosibles.TryGetValue(npc.FormID, posibles) Then
                Return String.Join(" | ", posibles.Select(Function(s) If(s = "", "(no name)", s)))
            End If
        End If
        Return NombreEfectivo(npc)
    End Function

    ''' <summary>El texto de `NPC_Data.ToString()` ("nombre [EditorID]" o el EditorID), con el nombre EFECTIVO. Lo usan los
    ''' mensajes de una operacion; la clave de orden usa <see cref="TextoDeLaFila"/>.</summary>
    Private Function TextoDeNpc(npc As NPC_Data) As String
        If npc Is Nothing Then Return ""
        Return TextoConNombre(npc, NombreEfectivo(npc))
    End Function

    ''' <summary>La clave de orden: el formato de <see cref="TextoDeNpc"/> con el nombre de la FILA, para que el arbol ordene
    ''' por lo que muestra.</summary>
    Private Function TextoDeLaFila(npc As NPC_Data) As String
        If npc Is Nothing Then Return ""
        Return TextoConNombre(npc, NombreDeLaFila(npc))
    End Function

    Private Shared Function TextoConNombre(npc As NPC_Data, nombre As String) As String
        If nombre <> "" Then Return $"{nombre} [{npc.EditorID}]"
        Return npc.EditorID
    End Function

    ''' <summary>For NPCs that inherit BaseData from a template, resolve the name from the chain.
    ''' <para>⛔⛔ POR LA SEDE UNICA (`NpcTemplateMaterializer.ResolverCadena`, puntos 11 y 12). El caminante
    ''' que habia aca cortaba MAL por dos lados: salteaba al NPC que ya tenia FULL propio aunque heredara Base
    ''' Data (el motor se lo pisa con el de la fuente: `NpcTemplateMaterializer.MaterializeBaseData`), y se
    ''' detenia en el primer eslabon CON nombre aunque ese eslabon tambien heredara. Ante una lista tomaba la
    ''' primera entrada con nombre. Sin hoja en pantalla la sede corta la lista como la corta el motor en carga
    ''' (FO4: bucket anterior; SSE: ultimo eslabon resuelto).</para>
    ''' <para>⛔ Y YA NO MUTA LA CACHE: el resultado va a <see cref="_nombresHeredados"/>.</para></summary>
    Private Sub ResolveInheritedFullNames()
        _nombresHeredados.Clear()
        _nombresPosibles.Clear()
        ' ⛔ RONDA 12 (rev-32): LEE la cache tal cual, NO la siembra. La siembra es de la carga (`SembrarCacheConLaCarga`):
        ' esto corre tambien desde el refresco de la sesion (commit del NPC Editor, Reset), y sembrar ahi re-insertaba en la
        ' cache la instancia MUTADA que Reset acababa de sacar.
        Dim leer = LectorDeLaSesion()
        Dim firma = NpcTemplateHelpers.FirmaDeRecord(_pluginManager)
        ' ⛔ Memo de UNA pasada (no `_lvlnLeavesCache`): en la carga esto corre ANTES de `BuildNPCClassification`
        ' (`ParseAllNPCs`: `ResolveInheritedFullNames` y despues `RebuildTreeModelCache`), asi que ese cache todavia es el
        ' del orden de carga ANTERIOR.
        ' pre-S7 paso 6c (rv-92): the row of possible names with the law at the session's «List level»
        _nivelDeLaFila = NpcStateResolver.NivelDeLaSesion
        Dim hojasDe = HojasDeLaFila(_nivelDeLaFila)
        _npcsConListaEnBaseData.Clear()
        For Each npc In _allNPCs
            ResolverNombreHeredado(npc, leer, firma)
            ResolverNombresPosibles(npc, leer, firma, hojasDe)
        Next
    End Sub

    ''' <summary>La entrada de UN NPC en <see cref="_nombresPosibles"/>. La usan la carga y el refresco de la sesion; la
    ''' publicacion no, porque la fila no depende de la hoja en pantalla (decision del usuario 2a, 1-oct-2026).</summary>
    Private Sub ResolverNombresPosibles(npc As NPC_Data, leer As Func(Of UInteger, NPC_Data), firma As Func(Of UInteger, String),
                                        hojasDe As Func(Of UInteger, List(Of UInteger)))
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return
        _nombresPosibles.Remove(npc.FormID)
        _npcsConListaEnBaseData.Remove(npc.FormID)
        ' pre-S7 paso 6c (rv-92 (1)): the entry exists for every NPC whose Base Data chain asks a list, even with one name left (the name at
        ' the session's level, not NombreEfectivo's, which follows the policy without a screen)
        Dim preguntoLista = False
        Dim hojasDeLaCadena = Function(lista As UInteger) As List(Of UInteger)
                                  preguntoLista = True
                                  Return hojasDe(lista)
                              End Function
        Dim fuentes = NpcTemplateMaterializer.FuentesPosibles(npc, NPC_TemplateCategory.BaseData, leer, hojasDeLaCadena, firma).Fuentes
        Dim nombres = fuentes.Select(AddressOf NpcTemplateMaterializer.FullQueDejaLaFuente).Distinct(StringComparer.Ordinal).ToList()
        If preguntoLista Then _npcsConListaEnBaseData.Add(npc.FormID)
        If preguntoLista AndAlso nombres.Count >= 1 Then _nombresPosibles(npc.FormID) = nombres
    End Sub

    ''' <summary>pre-S7 paso 6c (rv-92 (2), r7_rv92_nombres.md): a change of the «List level» re-arms the row of the NPC whose Base Data
    ''' chain asks a list, and of no other; then, for each NPC whose row changed, the session refresh's sequence (the derived caches without
    ''' sorting, ONE sort, the tree repopulated with the last filter). With the load running nothing of the universe is touched: the load
    ''' ends and re-arms once with the last value (<see cref="LoadDataAsync"/>). Returns whether a row changed.</summary>
    Private Function RearmarFilaDeNombresPorNivel() As Boolean
        If CargaEnCurso Then Return False
        Dim nivel = NpcStateResolver.NivelDeLaSesion
#If DEBUG Then
        ' mutant fila-nivel-viejo (6c, [nivel-cambia]): the change does not re-arm the row
        If NpcGateMutant.Activo("fila-nivel-viejo") Then Return False
#End If
        If nivel = _nivelDeLaFila Then Return False
        UniversoDeLaCarga.Tocado("MainForm.RearmarFilaDeNombresPorNivel")
        _nivelDeLaFila = nivel
        Dim leer = LectorDeLaSesion()
        Dim firma = NpcTemplateHelpers.FirmaDeRecord(_pluginManager)
        Dim hojasDe = HojasDeLaFila(nivel)
        Dim cambiados As New List(Of NPC_Data)
        For Each fid In _npcsConListaEnBaseData.ToList()
            Dim npc = _ctx.GetParsedNpc(fid)
            If npc Is Nothing Then Continue For
            Dim antes As List(Of String) = Nothing
            Dim habia = _nombresPosibles.TryGetValue(fid, antes)
            ResolverNombresPosibles(npc, leer, firma, hojasDe)
            Dim ahora As List(Of String) = Nothing
            Dim hay = _nombresPosibles.TryGetValue(fid, ahora)
            If habia <> hay OrElse (habia AndAlso Not antes.SequenceEqual(ahora, StringComparer.Ordinal)) Then cambiados.Add(npc)
        Next
        If cambiados.Count = 0 Then Return False
        For Each npc In cambiados
            RefrescarCachesDerivados(npc, ordenarAhora:=False)
        Next
        OrdenarNpcs()
        PopulateNPCTree(_ultimoFiltroPedido)
        Return True
    End Function

    ''' <summary>⛔⛔ RONDA 12 (rev-32): la SIEMBRA de la cache de la sesion con las instancias de `_allNPCs`. SOLO la carga
    ''' (`ParseAllNPCs`, y sus costuras de arnes): corre ANTES de `RebuildTreeModelCache`, con la cache recien vaciada,
    ''' para que la cadena de nombres heredados lea ESAS instancias (las que despues publica `RebuildTreeModelCache`) y
    ''' no copias parseadas aparte.
    ''' <para>⛔ NUNCA desde un refresco de la sesion: `_allNPCs` puede traer una instancia que la cache ya descarto
    ''' (Reset la saca porque el NPC Editor la muto), y `TryAdd` la volvia a instalar.</para></summary>
    Private Sub SembrarCacheConLaCarga()
        For Each n In _allNPCs
            If n IsNot Nothing Then _ctx.NpcCache.TryAdd(n.FormID, n)
        Next
    End Sub

    ''' <summary>⛔⛔ RONDA 12 (rev-32): LA SEDE del refresco de la sesion tras un cambio de records en memoria (commit del
    ''' NPC Editor y su deshacer, Reset). Una sola direccion: la CACHE manda y `_allNPCs` la sigue.
    ''' <list type="number">
    ''' <item>Los nombres heredados de todos por la sede de la carga (`ResolveInheritedFullNames`), leyendo la cache tal
    ''' cual (`_ctx.GetParsedNpc`: la instancia de la cache si esta; si Reset la saco, un parse LIMPIO del record, que queda
    ''' en la cache).</item>
    ''' <item>Cada entrada de `_allNPCs` pasa a ser la instancia de la cache (misma lectura). Asi la lista no retiene una
    ''' instancia descartada. Va DESPUES de los nombres a proposito: la lista nunca es fuente de la cache, y si alguien
    ''' vuelve a sembrar la cache con la lista dentro de la resolucion de nombres, la instancia descartada vuelve a los
    ''' nombres y el testigo (EstadoAbGate --g18, R12-rev32) lo ve.</item>
    ''' <item>Los caches derivados (`RefrescarCachesDerivados`, sin ordenar) de los que cambiaron de instancia o de nombre
    ''' heredado, salvo <paramref name="excluido"/> (el llamador lo refresca por su cuenta).</item>
    ''' </list>
    ''' Devuelve si refresco alguno: el llamador ordena una vez.</summary>
    Private Function RefrescarSesionTrasCambioDeRecords(excluido As NPC_Data) As Boolean
        Dim nombresAntes As New Dictionary(Of UInteger, String)(_nombresHeredados)
        Dim posiblesAntes As New Dictionary(Of UInteger, List(Of String))(_nombresPosibles)
        ResolveInheritedFullNames()
        Dim cambiados As New HashSet(Of UInteger)()
        Dim leer = LectorDeLaSesion()
        Dim firma = NpcTemplateHelpers.FirmaDeRecord(_pluginManager)
        Dim hojasDe = HojasDeLaFila(_nivelDeLaFila)
        For i = 0 To _allNPCs.Count - 1
            Dim n = _allNPCs(i)
            If n Is Nothing Then Continue For
            Dim deLaCache = _ctx.GetParsedNpc(n.FormID)
            If deLaCache IsNot Nothing AndAlso deLaCache IsNot n Then
                _allNPCs(i) = deLaCache
                cambiados.Add(n.FormID)
                ' Su PROPIA entrada se calculo arriba con las banderas de la instancia descartada: se rehace con la nueva
                ' por la sede de una entrada.
                ResolverNombreHeredado(deLaCache, leer, firma)
                ResolverNombresPosibles(deLaCache, leer, firma, hojasDe)
            End If
        Next
        Dim alguno = False
        For Each otro In _allNPCs
            If otro Is Nothing OrElse otro Is excluido Then Continue For
            Dim nA As String = Nothing, nD As String = Nothing
            Dim hayA = nombresAntes.TryGetValue(otro.FormID, nA)
            Dim hayD = _nombresHeredados.TryGetValue(otro.FormID, nD)
            ' ⛔ 1-oct-2026: y si cambio su CONJUNTO de nombres (p. ej. el FULL de una de sus hojas): la fila es el conjunto.
            Dim pA As List(Of String) = Nothing, pD As List(Of String) = Nothing
            Dim hayPA = posiblesAntes.TryGetValue(otro.FormID, pA)
            Dim hayPD = _nombresPosibles.TryGetValue(otro.FormID, pD)
            Dim posiblesCambiaron = hayPA <> hayPD OrElse (hayPA AndAlso Not pA.SequenceEqual(pD, StringComparer.Ordinal))
            If cambiados.Contains(otro.FormID) OrElse hayA <> hayD OrElse Not String.Equals(nA, nD, StringComparison.Ordinal) OrElse
               posiblesCambiaron Then
                RefrescarCachesDerivados(otro, ordenarAhora:=False)
                alguno = True
            End If
        Next
        Return alguno
    End Function

    ''' <summary>⛔⛔ RONDA 11 (aud-02): el nombre heredado lee la CACHE DE LA SESION (`_ctx.GetParsedNpc`), la MISMA fuente
    ''' que el panel y su titulo (`RecordDetailsTree`). Antes leia un lector propio que re-parseaba el plugin: un FULL
    ''' editado en la sesion (NPC Editor) se veia en el panel del heredero y NO en su fila del arbol ni en el buscador.
    ''' La razon vieja de no leer la cache (le escribiamos el nombre heredado al record cacheado) no existe desde el punto 12:
    ''' `ResolverNombreHeredado` escribe en <see cref="_nombresHeredados"/>, nunca en `Record.Name`.</summary>
    Private Function LectorDeLaSesion() As Func(Of UInteger, NPC_Data)
        Return AddressOf _ctx.GetParsedNpc
    End Function

    ''' <summary>⛔ RONDA 4 (rev-16): la entrada de UN NPC en <see cref="_nombresHeredados"/>. La usan la carga
    ''' (`ResolveInheritedFullNames`) y la publicacion del estado mostrado (`PublicarEstadoMostrado`): la politica de hoja
    ''' (`HojaDeListaPara`) depende de lo que esta en pantalla, asi que la entrada de la raiz que entra y la que sale se
    ''' rehacen ahi. Una sede para las dos, no dos copias del bucle.</summary>
    Private Sub ResolverNombreHeredado(npc As NPC_Data, leer As Func(Of UInteger, NPC_Data), firma As Func(Of UInteger, String))
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return
        _nombresHeredados.Remove(npc.FormID)
        If Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, NPC_TemplateCategory.BaseData) Then Return
        ' ⛔ R2 (ronda 2): la MISMA politica de hoja que el panel y el titulo (`HojaDeListaPara`), no "sin hoja".
        Dim r = NpcTemplateMaterializer.ResolverCadena(npc, NPC_TemplateCategory.BaseData, leer,
                                                       HojaDeListaPara(npc.FormID), firma)
        If r.Source Is Nothing OrElse r.Source.Record Is Nothing Then Return
        _nombresHeredados(npc.FormID) = NpcTemplateMaterializer.FullQueDejaLaFuente(r.Source)
    End Sub

    Private Sub RebuildTreeModelCache()
        _ctx.NpcCache = New System.Collections.Concurrent.ConcurrentDictionary(Of UInteger, NPC_Data)(
            _allNPCs.GroupBy(Function(n) n.FormID).Select(Function(g) g.First()).ToDictionary(Function(n) n.FormID))
        _templateDependencyMapCache = BuildTemplateDependencyMap(_ctx.NpcCache)
        _templateRootSourceIdsCache = BuildTemplateTreeRootSourceIds(_ctx.NpcCache, _templateDependencyMapCache)
        ' Pre-build per-NPC caches (searchable text + display label) en bulk una sola vez. La
        ' lectura per-keystroke pasa a Dictionary.TryGetValue O(1) sin string formatting.
        ' BuildNPCClassification() llamado a continuación pisa los caches y los rellena de nuevo
        ' — orden importa: classifications limpia ambos primero, así no acumulamos entries
        ' obsoletos.
        BuildNPCClassification()
        BuildSkinArmoUniverse()
        BuildOutfitUniverse()
        BuildLmSkinTemplateCache()
        BuildOverlayTemplateCache()
        ' Drop the LM custom-tint disk scan so it re-reads F4SE\Plugins\F4EE\Tints\ against the new load
        ' order; the RACE cache was just invalidated too, so they re-merge lazily on next use.
        LmCustomTintLoader.Invalidate()
        ' Mismo motivo para el registro de LUTs de pelo (LUTs\<plugin>\haircolors.json): se resuelve contra
        ' el load order (FormID local -> global) y contra el catálogo de RACE, los dos recién invalidados.
        ' Y se recarga EN SERIE acá mismo, no perezosamente: el bake lo consume desde un Parallel.ForEach
        ' por NPC, y despertarlo desde el fan-out hace que el lote dependa del scheduling.
        LmHairColorLutLoader.Invalidate()
        LmHairColorLutLoader.EnsureLoaded(_pluginManager)
        For Each npc In _ctx.NpcCache.Values
            RefrescarCachesDerivados(npc, ordenarAhora:=False)
        Next

        ' RESIEMBRA LA CLAVE DE ORDEN DE TODOS ⇒ TIENE QUE REORDENAR. `PopulateNPCTree` dejó de reordenar
        ' cada grupo por repoblado (ver OrdenarNpcs), o sea que ya no hay quien sane esto después: si la
        ' clave de alguno cambió acá, la lista queda mostrando el nombre nuevo en la posición vieja, sin
        ' un solo aviso. Es idempotente cuando nada cambió, así que se llama siempre y la invariante se
        ' restablece sola en vez de depender de que cada call site se acuerde.
        OrdenarNpcs()
        ' Load order changed: the advanced-filter caches are keyed by FormID (both the NPC results and
        ' the referenced HDPT/ARMO/RACE labels), so they cannot survive a different plugin set. Not
        ' rebuilt here — the index goes back to being lazy and re-fills only if a facet is used again.
        _filterIndex?.InvalidateAll()

        ' Drenar ACA y no solo en LoadDataAsync: los tres productores de avisos cuelgan de
        ' BuildNPCClassification, al que se vuelve desde el rebuild post-Save y desde el camino frio de
        ' PopulateNPCTree. LoadDataAsync corre UNA vez, en el arranque, asi que todo lo que se acumulara
        ' despues moria en silencio — incluido el caso feo: el readback post-save no puede releer un LVLN
        ' del plugin que la app acaba de escribir. No hace nada si no hay nada pendiente.
        ' DIFERIDO: un MessageBox modal bombea mensajes, y abrirlo en medio del rebuild deja reentrar a
        ' PopulateNPCTree -> RebuildTreeModelCache sobre los mismos diccionarios (la carrera que documenta
        ' FlushPendingLoadWarnings). Se muestra cuando el rebuild ya termino.
        ' F1-H7 (§2.10.8): desde la carga (el unico llamador fuera del hilo de la interfaz) NO se difiere: la continuacion de LoadDataAsync
        ' drena despues de su Await, con la carga terminada; diferirlo desde aca ponia un lector de la interfaz (FlushPendingLoadWarnings,
        ' que lee _pendingLoadWarnings) a correr mientras la tarea de la carga todavia no termino.
        If Not InvokeRequired AndAlso Not IsDisposed AndAlso IsHandleCreated Then BeginInvoke(Sub()
            UniversoDeLaCarga.Tocado("(lambda en MainForm.RebuildTreeModelCache MainForm.vb:3426)")
            FlushPendingLoadWarnings()
        End Sub)
    End Sub

    ''' <summary>Reescribe EN EL LUGAR los FormID provisionales de una lista del preset.
    ''' <para>⛔ Una sede, y no dos bucles copiados: hoy son dos listas y la tercera es la que se
    ''' olvida. Silenciosa por diseño — un FormID que no está en el mapa no se promovió y se queda
    ''' como está.</para></summary>
    Private Shared Sub RemapearLista(lista As List(Of UInteger),
                                     realGlobal As Dictionary(Of UInteger, UInteger))
        If lista Is Nothing Then Return
        For i = 0 To lista.Count - 1
            Dim mapped As UInteger
            If realGlobal.TryGetValue(lista(i), mapped) Then lista(i) = mapped
        Next
    End Sub

    ''' <summary>Filter the skin ARMO universe (built once at plugin load) by the race+gender of
    ''' the NPC currently being edited. An ARMO qualifies iff (a) at least one ARMA child has the
    ''' gender's skin TXST set (so the candidate is actually a body skin, not a placeholder) AND
    ''' (b) ARMO.RNAM matches OR at least one ARMA's RNAM/AdditionalRaces matches the NPC's race.
    ''' Returned tuples are (FormID, DisplayName) ready for direct assignment to a ComboBox.
    ''' DisplayName falls back to EditorID then to FormID-hex.</summary>
    Friend Function GetSkinArmoCandidates(npcRaceFID As UInteger, isFemale As Boolean) As List(Of (FormID As UInteger, DisplayName As String))
        Dim outList As New List(Of (FormID As UInteger, DisplayName As String))

        ' RECORD-derived portion (the _skinArmoUniverse sweep) is cached per (race, gender): parses are
        ' globally cached so the qualifying set is stable between reloads. The dirty ARMO drafts below are
        ' appended FRESH each call (they change as the user authors them) — mirror of GetArmoItemCandidatesWithDrafts.
        Dim cacheKey = (npcRaceFID, isFemale)
        Dim recordPortion As List(Of (FormID As UInteger, DisplayName As String)) = Nothing
        If Not _skinArmoCandidateCache.TryGetValue(cacheKey, recordPortion) Then
            recordPortion = New List(Of (FormID As UInteger, DisplayName As String))
            For Each armoFID In _skinArmoUniverse
                Dim armo As Canon.IArmo
                Try
                    ' EFECTIVA: decide que ARMO de piel va a USAR el motor; lee armatures y RNAM.
                    armo = _ctx.GetParsedArmoEfectivo(armoFID)
                Catch
                    Continue For
                End Try
                If armo Is Nothing Then Continue For
                If SkinArmoQualifies(armoFID, armo, npcRaceFID, isFemale) Then
                    Dim display As String = If(Not String.IsNullOrEmpty(armo.Name), armo.Name,
                                                If(Not String.IsNullOrEmpty(armo.EditorID), armo.EditorID,
                                                   armoFID.ToString("X8")))
                    recordPortion.Add((armoFID, display))
                End If
            Next
            _skinArmoCandidateCache(cacheKey) = recordPortion
        End If
        outList.AddRange(recordPortion)

        ' Dirty in-memory ARMO drafts — appended fresh (NOT cached; they change as the user authors them).
        ' Each must pass the SAME race/gender skin rule as a real candidate (SkinArmoQualifies): a draft
        ' qualifies as a skin iff one of its ARMA children (resolved via the now-draft-aware GetParsedArma)
        ' has the gender's skin TXST set and is race-valid. Drafts are NOT in _skinArmoUniverse, so a draft
        ' FormID can't double-list. Marker "(new)" mirrors how OTFT/LVLI drafts are surfaced.
        For Each d In _armoDrafts
            If Not d.IsDirty Then Continue For
            ' El borrador ES la vista canónica: nada que sintetizar.
            Dim armo As Canon.IArmo = d.Record
            If armo Is Nothing Then Continue For
            If SkinArmoQualifies(d.FormID, armo, npcRaceFID, isFemale) Then
                Dim display As String = If(Not String.IsNullOrEmpty(armo.Name), armo.Name,
                                            If(Not String.IsNullOrEmpty(armo.EditorID), armo.EditorID,
                                               d.FormID.ToString("X8")))
                ' An OVERRIDE draft shares a real skin ARMO's FormID (already in recordPortion) — REPLACE that
                ' entry in place so the combo lists the FormID ONCE with the draft's edited name, not a stale
                ' duplicate. A NEW draft (provisional FormID) appends.
                Dim entry = (d.FormID, display & "  (new)")
                Dim existingIdx = outList.FindIndex(Function(x) x.FormID = d.FormID)
                If existingIdx >= 0 Then outList(existingIdx) = entry Else outList.Add(entry)
            End If
        Next

        Return outList.OrderBy(Function(x) x.DisplayName, StringComparer.OrdinalIgnoreCase).ToList()
    End Function

    ''' <summary>Predicado del PICKER de Skin Armor (el botón "…" de Edit Body): el ARMO ocupa el slot
    ''' BODY del juego activo. Deliberadamente MUCHO más laxo que <see cref="SkinArmoQualifies"/>.
    '''
    ''' <para>QUÉ ES ESTE BOTÓN: el combo ya es la lista curada (raza + género + TXST de piel); el "…" es
    ''' la PUERTA DEL CASO EXTREMO, para lo que esa lista deja afuera. Por eso acá no se cura: se muestra
    ''' todo lo que tenga body y **elige el usuario**. Requisito textual suyo. No agregar filtros
    ''' "inteligentes" acá: se evaluó filtrar por "referenciado como WNAM" (177 filas en SSE / 173 en FO4,
    ''' semánticamente más lindo) y el usuario lo RECHAZÓ por curar.</para>
    '''
    ''' <para>NO exige raza, ni género, ni TXST de piel: el caso UBE probó que un ARMO de piel legítimo
    ''' puede no declarar TXST (NAM0=NAM1=0), así que exigirlo escondería justo lo que se quiere elegir.</para>
    '''
    ''' <para>Y NO lleva gate de POWER ARMOR, aunque el render/bake/<c>SkinArmoQualifies</c> sí lo tengan.
    ''' Se propuso y el usuario lo rechazó con la regla correcta: ese gate NO es data-driven —
    ''' <see cref="FindArmorTypePowerKeywordFid"/> barre los KYWD comparando el EditorID contra el string
    ''' literal "ArmorTypePower"— y un match por nombre no decide qué puede elegir el usuario. Consecuencia
    ''' asumida: en FO4 se listan los 8 ARMO de PA; elegir uno para un NPC no-PA lo deja sin cuerpo, y ése
    ''' es exactamente el caso extremo que este botón pone en manos del usuario. El gate sigue intacto
    ''' donde ya vivía.</para>
    '''
    ''' <para>Slot BODY **estricto** vía <see cref="BipedSlots.BodySlotBit"/> (SSE 32 / FO4 33), NO
    ''' <c>RegionMask(Body)</c>: esa unión agrupa Feet/Calves/Tail y Scalp, y MEDIDO deja entrar
    ''' <c>DremoraBoots</c> y <c>cc_Armor_Power_X01_Helm</c>.
    ''' <para>Volumen: <b>1169 de 3715 ARMO en SSE, 498 de 1045 en FO4</b> — medido con un probe .NET
    ''' contra la lib compilada y el load order REAL del usuario (Plugins.txt, post-merge de overrides), que
    ''' es lo que el picker efectivamente lista. No confundir con los conteos del parser Python del
    ''' scratchpad (4372/1025), que son PRE-merge y por eso difieren en SSE.</para>
    '''
    ''' <para>SIN MEMO, por MEDICIÓN: el gate en frío cuesta 17,5 ms (FO4) / 29,4 ms (SSE) una vez por
    ''' carga, y con los parses calientes 0,4/1,8 ms — un memo ahorraba 0 ms en FO4 y obligaba a dos reglas
    ''' extra (no cachear drafts, invalidar al recargar). Lo caro ya lo cachean GetParsedArmo/GetParsedArma.</para>
    '''
    ''' <para>Drafts propios DIRTY: siempre True, y detectados por PERTENENCIA a <c>_armoDrafts</c>, NO
    ''' por <c>Borradores.EsFormIdDeBorrador</c> — un draft OVERRIDE conserva su FormID REAL, así que el test de
    ''' forma cubriría sólo la mitad de los casos. Misma regla que "Own ARMO drafts are the user's OWN
    ''' creations — ALWAYS list them" (GetArmoItemCandidatesWithDrafts).</para></summary>
    Friend Function ArmoHasBodyArmature(armoFID As UInteger) As Boolean
        If armoFID = 0UI Then Return False

        Dim armo As Canon.IArmo = Nothing
        Try
            ' EFECTIVA: guarda de nulo del mismo camino cuyo footprint se arma abajo con la efectiva.
            armo = _ctx.GetParsedArmoEfectivo(armoFID)
        Catch
            Return False
        End Try
        If armo Is Nothing Then Return False

        ' Draft propio con cambios sin guardar: siempre listable, aunque todavía no tenga armatures.
        For Each d In _armoDrafts
            If d.IsDirty AndAlso d.FormID = armoFID Then Return True
        Next

        Dim bodyBit As UInteger = BipedSlots.BodySlotBit()
        If bodyBit = 0UI Then Return False

        ' Footprint del REGISTRO por la ley única (unión de los armatures que resuelven, sin filtro de
        ' raza/género, con el fallback al BOD2 propio del ARMO cuando ninguno resuelve — el render cae ahí
        ' al mesh de ARMO.MOD2, p.ej. robots). La pregunta acá es del registro, no del actor.
        ' SIN gate de power-armor, a propósito (ver EditBody_Form: el picker de Skin Armor lista las pieles
        ' de PA, que por definición son ARMO con ArmorTypePower). Por eso el contexto se arma acá y no con
        ' EquipCtx, que sí trae el gate.
        ' ⛔ El ARMO va por la vista EFECTIVA. El «la pregunta es del registro, no del actor» de
        ' arriba es sobre que GATES se aplican (raza, genero, power armor), NO sobre de que record
        ' salen los campos: la herencia por `TNAM` no es un gate, es parte de lo que el record
        ' SIGNIFICA para el motor. Y es `AddressOf`, sin parentesis: un grep de `GetParsedArmo(` no
        ' lo ve — por eso el nombre viejo se retiro y cada call site elige AL COMPILAR.
        ' ⛔ Este inicializador NO admite comentarios intercalados entre sus miembros (VB los
        ' desarma cuando uno de ellos es un lambda multilinea). Por eso esto va aca arriba.
        ' Los resolvers de EquipContext siguen pidiendo el modelo *_Data legado (Records\, no se toca):
        Dim recCtx As New EquipResolver.EquipContext With {
            .PluginManager = _pluginManager,
            .ArmoResolver = AddressOf _ctx.GetParsedArmoEfectivo,
            .ArmaResolver = AddressOf _ctx.GetParsedArma}
        Return (EquipResolver.BuildFootprint(armoFID, recCtx).RecordGeometryMask And bodyBit) <> 0UI
    End Function

    ''' <summary>The per-ARMO skin-candidate rule, shared by real records and ARMO drafts so both qualify
    ''' identically. An ARMO is a valid skin for (race, gender) iff: it survives the power-armor gate (no PA
    ''' skin for a non-PA race) AND (ARMO.RNAM matches the race OR some race-valid ARMA child does) AND at least
    ''' one race-valid ARMA child has the gender's skin TXST set (so it's a real body skin, not a placeholder).
    ''' ARMA children are resolved through <see cref="NpcRenderContext.GetParsedArma"/>, which now also resolves
    ''' draft ARMAs — so a draft ARMO whose children are draft ARMAs qualifies end-to-end.</summary>
    Private Function SkinArmoQualifies(armoFID As UInteger, armo As Canon.IArmo, npcRaceFID As UInteger, isFemale As Boolean) As Boolean
        ' Power-armor gate (same rule as the render): don't offer a power-armor skin for a non-PA race.
        If ArmoIsPowerArmor(armoFID) AndAlso Not RaceIsPowerArmor(npcRaceFID) Then Return False
        Dim raceMatch = (armo.Race = npcRaceFID)
        Dim genderMatch As Boolean = False
        For Each addon In Canon.CanonInterpretacion.LeerComplementos(armo)
            Dim arma As Canon.IArma
            Try
                arma = _ctx.GetParsedArma(addon.ArmaFormID)
            Catch
                Continue For
            End Try
            If arma Is Nothing Then Continue For
            Dim armaRaceOk = EquipResolver.ArmaMatchesRace(arma, npcRaceFID, _ctx.GetEffectiveArmorRaces(npcRaceFID))
            If armaRaceOk Then raceMatch = True
            Dim txst = If(isFemale, arma.FemaleSkinTexture, arma.MaleSkinTexture)
            If armaRaceOk AndAlso txst <> 0UI Then genderMatch = True
        Next
        Return raceMatch AndAlso genderMatch
    End Function

    ''' <summary>Walks the same chain the render uses (raw NPC.HCLF -> Traits template chain
    ''' -> RACE.{Male,Female}DefaultHairColorFormID with own-gender-first fallback) and returns
    ''' the HCLF FormID the engine would actually paint with for this NPC. Used by Edit Face to
    ''' pre-select the combo at form-open WITHOUT mutating the overlay (preserve semantic stays
    ''' intact). Returns 0 if the NPC has no resolvable HCLF anywhere up the chain.</summary>
    Friend Function ResolveEffectiveHairColorFormID(npcFormID As UInteger) As UInteger
        If npcFormID = 0UI Then Return 0UI
        Dim warnings As New List(Of String)
        ' Lo llama EditFace_Form para pre-seleccionar el combo de color. Sin el ancla hacia su PROPIO
        ' sorteo de la LVLN y el swatch mostraba el pelo de una hoja distinta a la del preview.
        ' pre-S7 paso 6d (rv6-09): la fuente de Traits por la politica de hoja de la app (HojaDeListaPara: la hoja de la ranura Traits
        ' del estado publicado de ESTE NPC, o la politica sin pantalla), por la sede de la cadena; antes se anclaba por el terminal
        ' (HojaDelAnclaPorTerminal, borrada en 6d) dentro de una resolucion suelta.
        Dim npc = _ctx.GetParsedNpc(npcFormID)
        If npc Is Nothing Then Return 0UI
        Dim fuente = NpcTemplateMaterializer.ResolveEffectiveSourceForEditor(npc, NPC_TemplateCategory.Traits, AddressOf _ctx.GetParsedNpc,
                                                                             HojaDeListaPara(npcFormID), NpcTemplateHelpers.FirmaDeRecord(_pluginManager))
        Dim traits = NpcStateFactory.CreateOwnTraitsState(If(fuente, npc), _pluginManager)
        If traits Is Nothing Then Return 0UI
        If traits.HairColorFormID <> 0UI Then Return traits.HairColorFormID

        Dim raceRec = _pluginManager.GetRecord(traits.RaceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return 0UI
        Dim race = _ctx.ParseRaceCanonCached(raceRec)
        If race Is Nothing Then Return 0UI

        ' HCLF\Default Hair Colors: array fijo de 2 (slot 0 = Male, slot 1 = Female) en la interfaz común.
        Dim hclf = race.DefaultHairColors
        Dim maleHcl As UInteger = If(hclf.Count > 0, hclf(0).DefaultHairColor, 0UI)
        Dim femaleHcl As UInteger = If(hclf.Count > 1, hclf(1).DefaultHairColor, 0UI)
        Dim ownGender = If(traits.IsFemale, femaleHcl, maleHcl)
        Dim otherGender = If(traits.IsFemale, maleHcl, femaleHcl)
        Return If(ownGender <> 0UI, ownGender, otherGender)
    End Function

    ''' <summary>Filter the LM skin templates cache by gender (gender=2 means unisex per
    ''' SkinInterface.h:38). Sorted by template.Sort then DisplayName, mirroring SkinInterface.cpp:610-611.</summary>
    Friend Function GetLmSkinTemplateCandidates(isFemale As Boolean) As List(Of LmSkinTemplate)
        Dim genderByte As Byte = If(isFemale, CByte(1), CByte(0))
        Dim filtered = _lmSkinTemplates.
            Where(Function(t) t.Gender = 2 OrElse t.Gender = genderByte).
            OrderBy(Function(t) t.Sort).
            ThenBy(Function(t) t.DisplayName, StringComparer.OrdinalIgnoreCase).
            ToList()
        Return filtered
    End Function

    ''' <summary>Best-effort display string for an ARMO FormID — used by Edit Body to add the
    ''' NPC's currently-effective WNAM at the top of the combo even when it falls outside the
    ''' filtered universe (e.g. an esoteric vanilla skin). Empty string if the FormID isn't an
    ''' ARMO record.</summary>
    Friend Function GetSkinArmoDisplayName(armoFID As UInteger) As String
        If armoFID = 0UI Then Return ""
        Dim armo As Canon.IArmo

        Try
            ' CRUDA: es el NOMBRE para mostrar, o sea que dice el archivo. Y da igual: la efectiva
            ' CONSERVA la identidad (EDID/FULL/FormID son del hijo en los dos juegos).
            armo = _ctx.GetParsedArmoCrudo(armoFID)
        Catch
            Return armoFID.ToString("X8")
        End Try
        If armo Is Nothing Then Return ""
        If Not String.IsNullOrEmpty(armo.Name) Then Return armo.Name
        If Not String.IsNullOrEmpty(armo.EditorID) Then Return armo.EditorID
        Return armoFID.ToString("X8")
    End Function

    ''' <summary>Builds the universe of ARMO FormIDs referenced as skin by any RACE or NPC_ in
    ''' the load order. Sweep is one-shot per plugin reload — runs inside RebuildTreeModelCache.
    ''' Cheaper than enumerating every ARMO record because most ARMOs are outfits/armor, never
    ''' skin; only the ones some record actually marks as skin are interesting. The race+gender
    ''' filter applied at combo-populate time runs over this set, not over the raw ARMO pool.</summary>
    Private Sub BuildSkinArmoUniverse()
        _skinArmoUniverse.Clear()
        ' NPC.WNAM contributions — _allNPCs is already parsed by this point.
        For Each npc In _allNPCs
            If npc.Record.Skin <> 0UI Then _skinArmoUniverse.Add(npc.Record.Skin)
        Next
        ' RACE.WNAM contributions. Se piden por TIPO: el índice por signature ya existe y lo mantiene
        ' el propio gestor. Antes se recorrían las 127.850 entradas de AllRecords comparando la
        ' signature cadena a cadena para quedarse con ~150 RACE — el mismo índice que la línea de al
        ' lado (BuildOutfitUniverse) ya usaba para los OTFT.
        Dim raceRecs = _pluginManager.GetRecordsOfType("RACE")
        If raceRecs IsNot Nothing Then
            For Each rec In raceRecs
                If rec Is Nothing Then Continue For
                Try
                    Dim pielRaza = Canon.CanonInterpretacion.SkinDe(_ctx.ParseRaceCanonCached(rec))
                    If pielRaza <> 0UI Then _skinArmoUniverse.Add(pielRaza)
                Catch
                End Try
            Next
        End If
    End Sub

    ''' <summary>Sweep all OTFT FormIDs in the load order into <see cref="_outfitUniverse"/>. Cheap —
    ''' no expansion here; the per-race/gender filter expands lazily in <see cref="GetOutfitCandidates"/>.
    ''' Runs once per plugin reload inside RebuildTreeModelCache, right after BuildSkinArmoUniverse.
    ''' Also clears the candidate cache so a reload doesn't serve stale lists.</summary>
    Private Sub BuildOutfitUniverse()
        _outfitUniverse.Clear()
        _outfitCandidateCache.Clear()
        _outfitAvailabilityCache.Clear()
        _armoItemCandidateCache.Clear()
        _skinArmoCandidateCache.Clear()
        ' Picker rows are derived from the same record universe — drop the cross-open per-signature cache
        ' too. This choke point runs on plugin (re)load (RebuildTreeModelCache) AND after a Save promotes
        ' drafts to real records (PromoteSavedDrafts → BuildOutfitUniverse), so both cases are covered here.
        FormIdPicker_Form.InvalidateSignatureCache()
        _outfitLeveledListCache = Nothing   ' OTFT-referenced LVLI set is derived from records → re-derive
        Dim otftRecs = _pluginManager.GetRecordsOfType("OTFT")
        If otftRecs Is Nothing Then Return
        For Each rec In otftRecs
            If rec Is Nothing Then Continue For
            _outfitUniverse.Add(rec.Header.FormID)
        Next
    End Sub


    ''' <summary>Outfits selectable for (race, gender). For each OTFT in the universe, deterministically
    ''' enumerate every possible terminal ARMO (<see cref="OutfitResolver.EnumerateAllTerminalArmos"/>)
    ''' and accept the OTFT if ANY of its ARMAs is valid for the race (RaceFormID ∪ AdditionalRaces)
    ''' AND carries a world mesh (matching the renderer's own gender-fallback rule for model paths).
    ''' <para>Filter is PER-ARMA, never by ARMO.RaceFormID: most vanilla clothing has RNAM=HumanRace,
    ''' so filtering by the ARMO would drop outfits valid for ghouls/other races (the closed
    ''' ghoul-outfit bug). Known deferred edge case: ghouls wearing human outfits whose ARMA doesn't
    ''' list GhoulRace won't pass this filter (23-armor-outfit-resolution).</para>
    ''' Cached per (race, gender) — the costly OTFT expansion + ARMA parse runs once per pair.</summary>
    Friend Function GetOutfitCandidates(npcRaceFID As UInteger, isFemale As Boolean) As List(Of (FormID As UInteger, DisplayName As String))
        Dim cacheKey = (npcRaceFID, isFemale)
        ' Cached OTFT sweep (the expensive part).
        Dim otftList As List(Of (FormID As UInteger, DisplayName As String)) = Nothing
        If Not _outfitCandidateCache.TryGetValue(cacheKey, otftList) Then
            otftList = New List(Of (FormID As UInteger, DisplayName As String))
            For Each otftFID In _outfitUniverse
                If OutfitHasValidArma(otftFID, npcRaceFID, isFemale) Then
                    otftList.Add((otftFID, GetOutfitDisplayName(otftFID)))
                End If
            Next
            otftList = otftList.OrderBy(Function(x) x.DisplayName, StringComparer.OrdinalIgnoreCase).ToList()
            _outfitCandidateCache(cacheKey) = otftList
        End If

        ' In-memory drafts authored in the Create tab — appended fresh (NOT cached, they change as the
        ' user authors them). Shown for any NPC (they're deliberate user creations); the render's
        ' per-ARMA race check drops any piece that doesn't fit the actual NPC. Marked "[draft]".
        ' Dedupe: an Override draft keeps the base OTFT's FormID, so it would otherwise show TWICE (the
        ' real OTFT row + a "[draft]" row, same FormID). Skip the draft row when its FormID is already
        ' listed — the existing row already resolves to the draft at render time (TryGetOutfitDraft wins),
        ' so one row is enough and it applies the modified outfit. (Operates on _outfitDrafts, which only
        ' changes on OK via RegisterOutfitDraft — the in-dialog Override↔New toggling never touches it, and
        ' the preview throwaway draft is excluded below.)
        If _outfitDrafts.Count = 0 Then Return otftList
        Dim result As New List(Of (FormID As UInteger, DisplayName As String))(otftList)
        For Each d In _outfitDrafts
            If d.FormID = OutfitDraft.PreviewDraftFormID Then Continue For   ' throwaway picker-preview draft
            ' An OVERRIDE draft keeps the base OTFT's FormID (already listed). REPLACE that row in place so the
            ' FormID shows ONCE with the draft's EDITED name (the old code kept the stale real name). A NEW draft
            ' (provisional FormID) appends. Render already resolves the draft (TryGetOutfitDraft wins).
            Dim entry = (d.FormID, d.Record.EditorID & "  [draft]")
            Dim idx = result.FindIndex(Function(x) x.FormID = d.FormID)
            If idx >= 0 Then result(idx) = entry Else result.Add(entry)
        Next
        Return result
    End Function

    ''' <summary>True if (race, gender) has at least one valid outfit. Early-exits on the first match
    ''' (cheaper than <see cref="GetOutfitCandidates"/>, which builds the whole sorted list), and
    ''' answers from the full-list cache when it's already populated. Cached per (race, gender) so the
    ''' render-complete button gate doesn't re-scan. Drives <see cref="UpdateEditOutfitEnabled"/> so
    ''' the button reflects real availability instead of being lit for every NPC.</summary>
    Private Function HasAnyOutfitCandidate(npcRaceFID As UInteger, isFemale As Boolean) As Boolean
        Dim cacheKey = (npcRaceFID, isFemale)
        Dim cachedBool As Boolean
        If _outfitAvailabilityCache.TryGetValue(cacheKey, cachedBool) Then Return cachedBool
        ' If the full candidate list was already built (picker opened before), answer from it.
        Dim cachedList As List(Of (FormID As UInteger, DisplayName As String)) = Nothing
        If _outfitCandidateCache.TryGetValue(cacheKey, cachedList) Then
            Dim fromList = cachedList.Count > 0
            _outfitAvailabilityCache(cacheKey) = fromList
            Return fromList
        End If
        ' Otherwise scan the universe, early-exiting on the first valid outfit.
        Dim result As Boolean = False
        For Each otftFID In _outfitUniverse
            If OutfitHasValidArma(otftFID, npcRaceFID, isFemale) Then
                result = True
                Exit For
            End If
        Next
        _outfitAvailabilityCache(cacheKey) = result
        Return result
    End Function

    ''' <summary>True if the OTFT resolves (over all possible realizations) to at least one ARMA valid
    ''' for the race + gender. Used by <see cref="GetOutfitCandidates"/>. Chequeo de raza por ARMA +
    ''' presencia de malla POR LA LEY ÚNICA (<see cref="EquipResolver.ResolverMalla"/>), que es la misma
    ''' que usa el colector para dibujar: malla de la ARMA y, si no la trae, world model del ARMO.</summary>
    Private Function OutfitHasValidArma(otftFID As UInteger, npcRaceFID As UInteger, isFemale As Boolean) As Boolean
        For Each armoFID In OutfitResolver.EnumerateAllTerminalArmos(otftFID, _pluginManager)
            Dim armo As Canon.IArmo
            Try
                ' CRUDA: los FormID ya vienen de `EnumerateAllTerminalArmos`, o sea que ya son
                ' terminales; con la efectiva el early-return devolveria la cruda igual.
                armo = _ctx.GetParsedArmoCrudo(armoFID)
            Catch
                Continue For
            End Try
            If armo Is Nothing Then Continue For
            ' Power-armor gate (same rule as the render): a PA ARMO is not a valid piece for a non-PA race
            ' (it'd be dropped at render). A mixed outfit still validates via its non-PA pieces; a purely-PA
            ' outfit won't list for a non-PA NPC.
            If ArmoIsPowerArmor(armoFID) AndAlso Not RaceIsPowerArmor(npcRaceFID) Then Continue For
            For Each addon In Canon.CanonInterpretacion.LeerComplementos(armo)
                Dim arma As Canon.IArma
                Try
                    arma = _ctx.GetParsedArma(addon.ArmaFormID)
                Catch
                    Continue For
                End Try
                If arma Is Nothing Then Continue For
                    Dim armaRaceOk = EquipResolver.ArmaMatchesRace(arma, npcRaceFID, _ctx.GetEffectiveArmorRaces(npcRaceFID))
                If Not armaRaceOk Then Continue For
                ' ⛔ Por la LEY, no por una tercera copia. Acá estaba escrito el criterio VIEJO —sólo la
                ' malla de la ARMA— mientras el docstring prometía «the same male/female fallback the
                ' renderer applies». No era cierto: al colector le falta ese `Or` y cae al world model del
                ' ARMO. Con la copia vieja, un atuendo cuya única prenda es del patrón robot no se listaba
                ' en el desplegable del NPC, aunque el render lo dibuja perfecto.
                If EquipResolver.ResolverMalla(arma, armo, isFemale).Fuente <> EquipResolver.FuenteDeMalla.Ninguna Then Return True
            Next
        Next
        Return False
    End Function

    ''' <summary>Display label for an OTFT FormID: EditorID if any, else hex. OTFTs carry no FULL name
    ''' (Canon.IOtft is FormID + EditorID + INAM array).</summary>
    Friend Function GetOutfitDisplayName(otftFID As UInteger) As String
        If otftFID = 0UI Then Return ""
        Dim draft = TryGetOutfitDraft(otftFID)
        If draft IsNot Nothing Then Return draft.Record.EditorID
        Dim rec = _pluginManager.GetRecord(otftFID)
        If rec Is Nothing OrElse rec.Header.Signature <> "OTFT" Then Return otftFID.ToString("X8")
        If Not String.IsNullOrEmpty(rec.EditorID) Then Return rec.EditorID
        Return otftFID.ToString("X8")
    End Function

    ''' <summary>La vista de borrador de atuendo que el camino de FONDO puede recorrer sin carrera: la
    ''' foto si existe, y el borrador vivo si no. Espejo de <see cref="ArmoDraftParaRender"/>.</summary>
    Friend Function OutfitDraftParaRender(formID As UInteger) As OutfitDraft
        Return _fotosOtft.ParaRender(formID)
    End Function

    ''' <summary>Return the in-memory outfit draft for <paramref name="formID"/>, or Nothing. Matches
    ''' both provisional (new, 0xFF sentinel) and override (existing FormID kept) drafts.</summary>
    Friend Function TryGetOutfitDraft(formID As UInteger) As OutfitDraft
        If formID = 0UI Then Return Nothing
        For Each d In _outfitDrafts
            If d.FormID = formID Then Return d
        Next
        Return Nothing
    End Function

    ''' <summary>The in-memory ARMO draft for <paramref name="formID"/>, or Nothing. Matches both provisional
    ''' (new, 0xFF sentinel) and override (existing FormID kept) drafts — mirror of <see cref="TryGetOutfitDraft"/>.</summary>
    Friend Function TryGetArmoDraft(formID As UInteger) As ArmoDraft
        If formID = 0UI Then Return Nothing
        For Each d In _armoDrafts
            If d.FormID = formID Then Return d
        Next
        Return Nothing
    End Function

    ''' <summary>The in-memory ARMA draft for <paramref name="formID"/>, or Nothing. Mirror of <see cref="TryGetArmoDraft"/>.</summary>
    Friend Function TryGetArmaDraft(formID As UInteger) As ArmaDraft
        If formID = 0UI Then Return Nothing
        For Each d In _armaDrafts
            If d.FormID = formID Then Return d
        Next
        Return Nothing
    End Function

    ''' <summary>Current preview context for the standalone ARMA/ARMO editors — the rendered NPC (0 = none) and its
    ''' gender, sourced from the render host's LastRenderedState. Used by the addon-entry modal's "Edit ARMA…"
    ''' button (and the outfit editor's "Edit armor") so the deep ARMA/ARMO editor previews on the right body.</summary>
    Friend Sub GetEditorPreviewContext(ByRef previewNpcFormID As UInteger, ByRef isFemale As Boolean)
        Dim st = _renderHost.LastRenderedState
        previewNpcFormID = If(st IsNot Nothing, st.RootNpcFormID, 0UI)
        isFemale = (st IsNot Nothing AndAlso st.IsFemale)
    End Sub

    ''' <summary>The current preview NPC's resolved skin ARMO FormID (already NPC.WNAM ?? RACE.WNAM), or 0 when no
    ''' NPC is loaded. The naked-body ARMO is gender-neutral (its ARMAs carry both MOD2/MOD3), so the ARMA editor's
    ''' Estimate reads whichever gender it needs from it, per gender, and falls back to the race skin only when this
    ''' skin has no mesh for a gender.</summary>
    Friend Function GetCurrentPreviewSkinFormID() As UInteger
        Dim st = If(_renderHost.CurrentBaseState, _renderHost.LastRenderedState)
        Return If(st IsNot Nothing, st.SkinFormID, 0UI)
    End Function

    ''' <summary>The race the preview actor is ACTUALLY rendered as — the same <c>state.RaceFormID</c> the mesh
    ''' collector gates every ARMA against. NOT the same as the race an editor was opened with (the ARMA/ARMO
    ''' editors are handed the owning ARMO's RNAM, which may differ), so any UI that mirrors the render's race
    ''' filter must read it from here. 0 when no NPC is loaded.</summary>
    Friend Function GetCurrentPreviewRaceFormID() As UInteger
        Dim st = If(_renderHost.CurrentBaseState, _renderHost.LastRenderedState)
        Return If(st IsNot Nothing, st.RaceFormID, 0UI)
    End Function

    ''' <summary>The in-memory MSWP draft for <paramref name="formID"/>, or Nothing. Mirror of <see cref="TryGetArmoDraft"/>.</summary>
    Friend Function TryGetMswpDraft(formID As UInteger) As MswpDraft
        If formID = 0UI Then Return Nothing
        For Each d In _mswpDrafts
            If d.FormID = formID Then Return d
        Next
        Return Nothing
    End Function

    ' =====================================================================
    ' ARMA Editor (ArmaEditor_Form) — draft registrars + read access.
    ' Mirror of RegisterOutfitDraft/TryGetOutfitDraft (same replace-by-FormID
    ' semantics, same shared AllocateDraftFormID counter). The form mutates
    ' these lists; the existing Save ESP flow persists the transitive closure.
    ' =====================================================================

    ''' <summary>MainForm's canonical per-NPC overlay dict (shared BY REFERENCE) — the Armor Editor's
    ''' NpcRenderHost reads overlays from here, exactly like OutfitPicker_Form does, so the preview reflects
    ''' the NPC's committed look. Read-only handle; the editor never writes the outfit override into it (it
    ''' uses the host-scoped OutfitPreviewOverride via PreviewOutfitInHostAsync instead).</summary>
    Friend ReadOnly Property AppliedPresetsForEditor As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset)
        Get
            Return _appliedPresets
        End Get
    End Property

    ''' <summary>Snapshot (copy) of the current ARMO drafts — the editor's draft list reads from this.</summary>
    Friend Function ArmoDrafts() As List(Of ArmoDraft)
        Return New List(Of ArmoDraft)(_armoDrafts)
    End Function

    ''' <summary>Snapshot (copy) of the current ARMA drafts.</summary>
    Friend Function ArmaDrafts() As List(Of ArmaDraft)
        Return New List(Of ArmaDraft)(_armaDrafts)
    End Function

    ''' <summary>Snapshot (copy) of the current MSWP drafts.</summary>
    Friend Function MswpDrafts() As List(Of MswpDraft)
        Return New List(Of MswpDraft)(_mswpDrafts)
    End Function

    ''' <summary>Snapshot (copy) of the current outfit (OTFT) drafts. Used by the Edit-Outfit dialog's
    ''' "My outfit drafts" panel (edit / delete / revert). Callers filter out the transient
    ''' <see cref="OutfitDraft.PreviewDraftFormID"/> sentinel themselves.</summary>
    Friend Function OutfitDrafts() As List(Of OutfitDraft)
        Return New List(Of OutfitDraft)(_outfitDrafts)
    End Function

    ''' <summary>Real records of signature <paramref name="sig"/> this app AUTHORED — identified by their WINNING
    ''' version living in a plugin THIS app wrote (TES4.CNAM = NPC Manager marker, via
    ''' <see cref="PluginManager.IsNpcManagerPlugin"/>). Catches both NEW records (npcm_ EDID) and OVERRIDES
    ''' (which keep the original EDID) uniformly, and survives app restarts. Returned as (FormID, EditorID,
    ''' DisplayName) so the "Edit mine…" picker lists them alongside unsaved drafts and re-opens one as an override.</summary>
    Friend Function GetAuthoredRecords(sig As String) As List(Of (FormID As UInteger, EditorID As String, DisplayName As String))
        Dim result As New List(Of (FormID As UInteger, EditorID As String, DisplayName As String))
        Dim recs = _pluginManager.GetRecordsOfType(sig)
        If recs Is Nothing Then Return result
        For Each rec In recs
            If rec Is Nothing Then Continue For
            If _pluginManager.IsNpcManagerPlugin(rec.SourcePluginName) AndAlso Not _recordsToRemove.Contains(rec.Header.FormID) Then
                result.Add((rec.Header.FormID, If(rec.EditorID, ""), GetRecordDisplayNameForEditor(rec.Header.FormID)))
            End If
        Next
        Return result
    End Function

    ''' <summary>GLOBAL FormIDs the user marked for REMOVAL from their plugin (Delete of a saved NEW record /
    ''' Revert of a saved OVERRIDE). Hidden from the "my records" lists immediately; the real removal happens on the
    ''' next Save (the saver's Phase 2a skips them, so a new record vanishes and an override reverts to the original),
    ''' after which this is cleared.</summary>
    Private ReadOnly _recordsToRemove As New HashSet(Of UInteger)

    ''' <summary>True if the KYWD <paramref name="fid"/> is an ATTACH-POINT keyword — the AUTHORITATIVE test
    ''' (NOT a name heuristic): its KYWD.TNAM 'Type' == 2 ('Attach Point'). Filters the ARMO
    ''' APPR (Attach Parent Slots) picker to real attach-point
    ''' keywords; the picker's "Show all" checkbox escapes the filter.</summary>
    Friend Function IsAttachPointKeyword(fid As UInteger) As Boolean
        If fid = 0UI Then Return False
        Dim rec = _pluginManager.GetRecord(fid)
        If rec Is Nothing OrElse rec.Header.Signature <> "KYWD" Then Return False
        Dim tnam = rec.GetSubrecord("TNAM")
        If Not tnam.HasValue OrElse tnam.Value.Data Is Nothing OrElse tnam.Value.Data.Length < 4 Then Return False
        Return BitConverter.ToUInt32(tnam.Value.Data, 0) = 2UI
    End Function

    ''' <summary>Mark a SAVED authored record for removal on the next Save.</summary>
    Friend Sub MarkRecordForRemoval(formID As UInteger)
        If formID <> 0UI Then _recordsToRemove.Add(formID)
    End Sub

    ''' <summary>Revert an app override IN MEMORY so the editor/render/pickers immediately resolve the FormID to the
    ''' mod's WINNING record again (the last non-app override) instead of the just-reverted app override — or drop it
    ''' when the app created it new. Pairs with <see cref="MarkRecordForRemoval"/> (which drops it from the FILE on the
    ''' next Save): together, revert is consistent in memory AND on disk without a full reload. Clears the render
    ''' context's parse caches so the next parse/render reflects the restored record. No-op when nothing changed.</summary>
    Friend Sub RevertAppOverrideInMemory(formID As UInteger)
        If formID = 0UI Then Return
        ' TARGETED invalidation (only the reverted record) — NOT InvalidateParseCaches(): a full Clear() mid-session
        ' races in-flight background renders and blanks the whole scene intermittently.
        If _pluginManager.RevertAppOverride(formID) Then _ctx.InvalidateRecord(formID)
    End Sub

    ''' <summary>¿Este FormID es un record REAL, escrito por ESTA app, y todavía no marcado para
    ''' quitar? Es el MISMO predicado que <see cref="GetAuthoredRecords"/> aplica por firma, pero
    ''' preguntado por FormID.
    ''' <para>⛔⛔ <b>SIN ESTO LA BAJA CAE A «quitar guardado» SOBRE CUALQUIER FILA.</b> La rama de
    ''' <c>BorradoDeBorradores.Planear</c> que atiende a los records ya guardados se elegía por
    ''' DESCARTE —«no hay borrador vivo ⇒ debe ser uno mío»— y decidía «nuevo vs override» mirando
    ''' si el EDID empieza con <c>npcm_</c>. Sobre una fila VANILLA del orden de carga eso ofrecía
    ''' «Revert saved…», y el «Sí» metía un record de Bethesda en <c>_recordsToRemove</c>: el
    ''' guardado siguiente lo dejaba caer del plugin del usuario.</para>
    ''' <para>⛔ Las dos mitades hacen falta. <c>IsNpcManagerPlugin</c> sola deja re-marcar lo ya
    ''' marcado —el record sigue en <c>AllRecords</c> hasta el próximo Save—, y el selector volvería
    ''' a ofrecer un gesto que ya no hace nada; <c>_recordsToRemove</c> sola no distingue vanilla.</para></summary>
    Friend Function EsRecordPropioVivo(formID As UInteger) As Boolean
        If formID = 0UI OrElse _pluginManager Is Nothing Then Return False
        If _recordsToRemove.Contains(formID) Then Return False
        Dim rec = _pluginManager.GetRecord(formID)
        If rec Is Nothing Then Return False
        Return _pluginManager.IsNpcManagerPlugin(rec.SourcePluginName)
    End Function

#If DEBUG Then
    ''' <summary>¿Este FormID quedó marcado para quitar en el próximo guardado? Lo pregunta el testigo
    ''' de la baja: revertir un override sin esta marca deja que la fase 2a lo vuelva a preservar, y el
    ''' record revertido se sigue escribiendo al .esp.</summary>
    Friend Function RecordsToRemoveContiene(formID As UInteger) As Boolean
        Return formID <> 0UI AndAlso _recordsToRemove.Contains(formID)
    End Function
#End If

    ''' <summary>Snapshot of the FormIDs marked for removal — passed to the save via SaveContext.RecordsToRemove.</summary>
    Friend Function RecordsToRemove() As HashSet(Of UInteger)
        Return New HashSet(Of UInteger)(_recordsToRemove)
    End Function

    ''' <summary>FormIDs of the real OTFT records this app AUTHORED — winning version in a plugin this app wrote
    ''' (<see cref="PluginManager.IsNpcManagerPlugin"/>), so both NEW and OVERRIDE outfits count. The Edit-Outfit
    ''' "My outfit drafts" tab lists these alongside the unsaved drafts; double-click re-opens as override.</summary>
    Friend Function GetAuthoredOutfitFormIDs() As List(Of UInteger)
        Dim result As New List(Of UInteger)
        Dim recs = _pluginManager.GetRecordsOfType("OTFT")
        If recs Is Nothing Then Return result
        For Each rec In recs
            If rec Is Nothing Then Continue For
            If _pluginManager.IsNpcManagerPlugin(rec.SourcePluginName) AndAlso Not _recordsToRemove.Contains(rec.Header.FormID) Then result.Add(rec.Header.FormID)
        Next
        Return result
    End Function

    ''' <summary>REGISTRAR ES UN SOLO GESTO, Y EN ESTE ORDEN: <b>primero la foto, después la lista</b>.
    '''
    ''' <para>⛔ LA FOTO ES EL REGISTRO AUTORITATIVO PARA EL FONDO; la lista viva es sólo el ORDEN del
    ''' guardado y vive en el hilo de UI. Con el orden invertido —lista primero, foto después— hay una
    ''' ventana real en la que el borrador YA está en la lista y TODAVÍA no tiene foto: el fondo no la
    ''' encuentra y, mientras existía el fallback, salía a enumerar la lista viva justo cuando la UI la
    ''' está mutando. Publicando primero, el fondo nunca ve «en la lista y sin foto», y el estado
    ''' intermedio que sí puede ver —«con foto y todavía no en la lista»— es inofensivo: la lista no la
    ''' lee nadie desde el fondo.</para>
    ''' <para>⛔ Y es UNA costura para las cinco clases, no cinco copias del orden: el sexto productor no
    ''' puede invertirlo porque no escribe el orden — lo hereda. La <c>List</c> se mantiene con Remove+Add
    ''' (append al final) porque ESE orden decide qué FormID le toca a cada record nuevo en el .esp.</para>
    ''' <param name="idDe">Cómo sacarle el FormID a un borrador de esta clase: es lo único que cambia
    ''' entre las cinco.</param></summary>
    Private Sub RegistrarConFoto(Of TD As Class, TV As Class)(
            lista As List(Of TD), fotos As FotosDeBorrador(Of TV),
            d As TD, fid As UInteger, vista As TV, idDe As Func(Of TD, UInteger))
        If d Is Nothing Then Return
        ' 1) LA FOTO PRIMERO. Si tira, no se toca la lista: mejor no registrado que registrado e invisible.
        fotos.Publicar(fid, vista)
        ' 2) Y DESPUES la lista, con la semantica de siempre (reemplaza por FormID, agrega al final).
        Dim existing = lista.FirstOrDefault(Function(x) idDe(x) = fid)
        If existing IsNot Nothing Then lista.Remove(existing)
        lista.Add(d)
    End Sub

    ''' <summary>BAJAR ES EL GESTO SIMÉTRICO, Y EN EL ORDEN INVERSO: <b>primero la lista, después la
    ''' foto</b>. Así el fondo nunca ve «sin foto pero en la lista»; el estado intermedio que puede ver
    ''' —«fuera de la lista y con foto todavía»— es el mismo que ya veía y no rompe nada: sigue
    ''' resolviendo el borrador un instante más.</summary>
    Private Sub BajarConFoto(Of TD As Class, TV As Class)(
            lista As List(Of TD), fotos As FotosDeBorrador(Of TV),
            fid As UInteger, idDe As Func(Of TD, UInteger))
        Dim existing = lista.FirstOrDefault(Function(x) idDe(x) = fid)
        If existing IsNot Nothing Then lista.Remove(existing)
        fotos.Retirar(fid)
    End Sub

    ''' <summary>Register/replace an ARMO draft (by FormID). Seen by the draft-aware render resolver
    ''' (<see cref="NpcRenderContext.ArmoDraftResolver"/> → la FOTO) and the Save flow. Mirror of
    ''' <see cref="RegisterOutfitDraft"/>. El orden del gesto lo pone <see cref="RegistrarConFoto"/>.</summary>
    Friend Sub RegisterArmoDraft(d As ArmoDraft)
        If d Is Nothing Then Return
        RegistrarConFoto(_armoDrafts, _fotosArmo, d, d.FormID, d.Record, Function(x) x.FormID)
    End Sub

    ''' <summary>Las fotos inmutables que consulta el RENDER, una instancia por clase de borrador. Toda
    ''' la ley —publicar, retirar y el orden foto-antes-que-vivo— vive en <see cref="FotosDeBorrador(Of TVista)"/>:
    ''' UNA ley, CINCO instancias (ARMO, ARMA, MSWP, OTFT y LVLI). Se construyen en el constructor, antes
    ''' de cablear los resolvedores.</summary>
    Private _fotosArmo As FotosDeBorrador(Of Canon.IArmo)
    ''' <summary>La foto del borrador de ATUENDO. Cierra la última carrera conocida del carril:
    ''' <c>BuildOutfitComboEntries</c> corre adentro de <c>Await Task.Run</c> (MainForm :5653, :5752,
    ''' :9430) y desde ahí se recorría la lista VIVA de borradores —y el árbol del record, y las
    ''' realizaciones— mientras el hilo de UI hacía Add/Remove y editaba.</summary>
    Private _fotosOtft As FotosDeBorrador(Of OutfitDraft)
    Private _fotosLvli As FotosDeBorrador(Of Canon.ILvli)
    Private _fotosArma As FotosDeBorrador(Of Canon.IArma)
    Private _fotosMswp As FotosDeBorrador(Of Canon.IMswp)
    ''' <summary>Las fotos de las tres clases nuevas. Verificado antes de agregarlas —la lección de la
    ''' foto de atuendo—: ninguno de los tres borradores lleva estado FUERA del record, así que el
    ''' clonador canónico alcanza y la foto es el borrador entero.</summary>
    Private _fotosHdpt As FotosDeBorrador(Of Canon.IHdpt)
    Private _fotosTxst As FotosDeBorrador(Of Canon.ITxst)
    Private _fotosFlst As FotosDeBorrador(Of Canon.IFlst)

    ''' <summary>LA SEDE de resolución de head parts de esta sesión. Se construye UNA vez y la comparten
    ''' el render (por <c>NpcRenderContext.HeadParts</c>) y el BAKE (por parámetro, porque no tiene
    ''' contexto). Ver <see cref="ResolucionDeHeadParts"/>.</summary>
    Private _resHeadParts As ResolucionDeHeadParts

    ''' <summary>La vista de borrador que el RENDER puede recorrer sin carrera: la foto si existe, y el
    ''' borrador vivo si no. Ver <see cref="FotosDeBorrador(Of TVista).ParaRender"/>.</summary>
    Friend Function ArmoDraftParaRender(formID As UInteger) As Canon.IArmo
        Return _fotosArmo.ParaRender(formID)
    End Function

    ''' <summary>Register/replace an ARMA draft (by FormID). Mirror of <see cref="RegisterArmoDraft"/>.</summary>
    Friend Sub RegisterArmaDraft(d As ArmaDraft)
        If d Is Nothing Then Return
        ' Mismo contrato que ARMO, y el MISMO gesto: `ArmaDraftResolver` servia el arbol VIVO al hilo del
        ' render -la misma carrera que la foto de ARMO vino a cerrar, sin la foto-.
        RegistrarConFoto(_armaDrafts, _fotosArma, d, d.FormID, d.Record, Function(x) x.FormID)
    End Sub

    ''' <summary>Register/replace an MSWP draft (by FormID). Mirror of <see cref="RegisterArmoDraft"/>.</summary>
    Friend Sub RegisterMswpDraft(d As MswpDraft)
        If d Is Nothing Then Return
        ' Idem. `BuildMswpDataFromDraft` decia que copiaba las sustituciones y devolvia el arbol vivo.
        RegistrarConFoto(_mswpDrafts, _fotosMswp, d, d.FormID, d.Record, Function(x) x.FormID)
    End Sub

    ''' <summary>Register/replace an HDPT draft (by FormID). Lo ve la SEDE de resolución
    ''' (<see cref="ResolucionDeHeadParts"/> → la FOTO), y por ella el render, el bake, el guardado, el
    ''' picker y el filtro. Mismo gesto que <see cref="RegisterArmoDraft"/>.</summary>
    Friend Sub RegisterHdptDraft(d As HdptDraft)
        If d Is Nothing Then Return
        RegistrarConFoto(_hdptDrafts, _fotosHdpt, d, d.FormID, d.Record, Function(x) x.FormID)
    End Sub

    ''' <summary>Register/replace a TXST draft (by FormID). Espejo de <see cref="RegisterHdptDraft"/>.</summary>
    Friend Sub RegisterTxstDraft(d As TxstDraft)
        If d Is Nothing Then Return
        RegistrarConFoto(_txstDrafts, _fotosTxst, d, d.FormID, d.Record, Function(x) x.FormID)
    End Sub

    ''' <summary>Register/replace an FLST draft (by FormID). Espejo de <see cref="RegisterHdptDraft"/>.</summary>
    Friend Sub RegisterFlstDraft(d As FlstDraft)
        If d Is Nothing Then Return
        RegistrarConFoto(_flstDrafts, _fotosFlst, d, d.FormID, d.Record, Function(x) x.FormID)
    End Sub

    ''' <summary>Drop an HDPT draft (by FormID). Used by "Delete draft".</summary>
    Friend Sub UnregisterHdptDraft(formID As UInteger)
        BajarConFoto(_hdptDrafts, _fotosHdpt, formID, Function(x) x.FormID)
    End Sub

    ''' <summary>Drop a TXST draft (by FormID).</summary>
    Friend Sub UnregisterTxstDraft(formID As UInteger)
        BajarConFoto(_txstDrafts, _fotosTxst, formID, Function(x) x.FormID)
    End Sub

    ''' <summary>Drop an FLST draft (by FormID).</summary>
    Friend Sub UnregisterFlstDraft(formID As UInteger)
        BajarConFoto(_flstDrafts, _fotosFlst, formID, Function(x) x.FormID)
    End Sub

    ''' <summary>El borrador de HDPT de ese FormID, o Nothing.</summary>
    Friend Function HdptDraftPorFormId(fid As UInteger) As HdptDraft
        If fid = 0UI Then Return Nothing
        For Each d In _hdptDrafts
            If d IsNot Nothing AndAlso d.FormID = fid Then Return d
        Next
        Return Nothing
    End Function

    ''' <summary>El borrador de TXST de ese FormID, o Nothing.</summary>
    Friend Function TxstDraftPorFormId(fid As UInteger) As TxstDraft
        If fid = 0UI Then Return Nothing
        For Each d In _txstDrafts
            If d IsNot Nothing AndAlso d.FormID = fid Then Return d
        Next
        Return Nothing
    End Function

    ''' <summary>El borrador de FLST de ese FormID, o Nothing.</summary>
    Friend Function FlstDraftPorFormId(fid As UInteger) As FlstDraft
        If fid = 0UI Then Return Nothing
        For Each d In _flstDrafts
            If d IsNot Nothing AndAlso d.FormID = fid Then Return d
        Next
        Return Nothing
    End Function

    ''' <summary>Si <paramref name="fid"/> es un TXST REAL, arma y registra un borrador OVERRIDE sobre
    ''' una COPIA de su record, para que «New / Edit TXST…» edite EL QUE ESTÁ en vez de abrir uno vacío.
    ''' Nothing si no resuelve a TXST o ya es un borrador. Gemela de
    ''' <see cref="BuildMswpOverrideDraftFromReal"/>.</summary>
    Friend Function BuildTxstOverrideDraftFromReal(fid As UInteger) As TxstDraft
        If fid = 0UI OrElse Borradores.EsFormIdDeBorrador(fid) Then Return Nothing
        Dim rec = _pluginManager.GetRecord(fid)
        If rec Is Nothing OrElse rec.Header.Signature <> "TXST" Then Return Nothing
        Dim d = TxstDraft.Edicion(rec, _pluginManager)
        If d Is Nothing Then Return Nothing
        RegisterTxstDraft(d)
        Return d
    End Function

    ''' <summary>Idem para FLST. Ver <see cref="BuildTxstOverrideDraftFromReal"/>.</summary>
    Friend Function BuildFlstOverrideDraftFromReal(fid As UInteger) As FlstDraft
        If fid = 0UI OrElse Borradores.EsFormIdDeBorrador(fid) Then Return Nothing
        Dim rec = _pluginManager.GetRecord(fid)
        If rec Is Nothing OrElse rec.Header.Signature <> "FLST" Then Return Nothing
        Dim d = FlstDraft.Edicion(rec, _pluginManager)
        If d Is Nothing Then Return Nothing
        RegisterFlstDraft(d)
        Return d
    End Function

    ''' <summary>Snapshot (copia) de los borradores de HDPT. La lista VIVA es el orden del guardado y
    ''' vive en el hilo de UI; esto es lo que leen los editores.</summary>
    Friend Function HdptDrafts() As List(Of HdptDraft)
        Return New List(Of HdptDraft)(_hdptDrafts)
    End Function

    ''' <summary>Snapshot (copia) de los borradores de TXST.</summary>
    Friend Function TxstDrafts() As List(Of TxstDraft)
        Return New List(Of TxstDraft)(_txstDrafts)
    End Function

    ''' <summary>Snapshot (copia) de los borradores de FLST.</summary>
    Friend Function FlstDrafts() As List(Of FlstDraft)
        Return New List(Of FlstDraft)(_flstDrafts)
    End Function

    ''' <summary>La SEDE de resolución de head parts de esta sesión, para quien no tiene el
    ''' <c>NpcRenderContext</c> — el BAKE, y los editores. ⛔ Se EXPONE la misma instancia a propósito:
    ''' dos instancias serían dos cachés y dos respuestas posibles para el mismo FormID, que es
    ''' exactamente la divergencia RENDER≠BAKE que esta sede vino a cerrar.</summary>
    Friend ReadOnly Property HeadPartsResolution As ResolucionDeHeadParts
        Get
            Return _resHeadParts
        End Get
    End Property

    ''' <summary>Drop an ARMO draft (by FormID). Used by "Delete draft".</summary>
    Friend Sub UnregisterArmoDraft(formID As UInteger)
        ' ⛔ La FOTO se retira con el borrador, y en el orden que pone `BajarConFoto`: el dueño es el
        ' registro. Sin esto la foto le SOBREVIVE al borrador y el fondo -que hoy lee SOLO la foto- lo
        ' sigue resolviendo para siempre.
        BajarConFoto(_armoDrafts, _fotosArmo, formID, Function(x) x.FormID)
    End Sub

    ''' <summary>Drop an ARMA draft (by FormID).</summary>
    Friend Sub UnregisterArmaDraft(formID As UInteger)
        BajarConFoto(_armaDrafts, _fotosArma, formID, Function(x) x.FormID)
    End Sub

    ''' <summary>Drop an MSWP draft (by FormID).</summary>
    Friend Sub UnregisterMswpDraft(formID As UInteger)
        BajarConFoto(_mswpDrafts, _fotosMswp, formID, Function(x) x.FormID)
    End Sub

    ''' <summary>Human-readable list of everything that currently REFERENCES the draft with
    ''' <paramref name="formID"/>: other in-memory drafts (an ARMO draft's addon ARMA or material swap, an ARMA
    ''' draft's material swap, an outfit draft's item, a leveled-list draft's entry) AND per-NPC assignments
    ''' (a WNAM skin or default-outfit override in an applied preset). EMPTY ⇒ nothing points at it, so a NEW
    ''' draft (provisional FormID) can be deleted without dangling any reference. Callers only need this for NEW
    ''' drafts — an OVERRIDE draft is REVERTED (unregistered), which is always safe because every reference
    ''' resolves by FormID to the still-existing real record. Pure read-only scan.</summary>
    Friend Function GetDraftReferrers(formID As UInteger) As List(Of String)
        Return ReferrersDeBorrador(formID, Nothing)
    End Function

    ''' <summary>¿A <paramref name="formID"/> lo referencia algo que NO esté en
    ''' <paramref name="ignorarLvli"/>? Misma pregunta que <see cref="GetDraftReferrers"/> y por el MISMO
    ''' censo; lo único que cambia es que los borradores de lista por nivel de ese conjunto no cuentan como
    ''' referrers.
    ''' <para>⛔ Existe para el cierre del selector de atuendos: cuando se van a dar de baja VARIAS listas
    ''' juntas, una que sólo la referencia OTRA que también se va no está viva — está abandonada igual. Sin
    ''' el conjunto, la primera pasada las salva mutuamente y queda el huérfano de segundo nivel. Ver
    ''' <c>OutfitPicker_Form.PlanDeCierreDeListas</c>.</para></summary>
    Friend Function TieneReferrerFueraDe(formID As UInteger, ignorarLvli As ICollection(Of UInteger)) As Boolean
        Return ReferrersDeBorrador(formID, ignorarLvli).Count > 0
    End Function

    Private Function ReferrersDeBorrador(formID As UInteger, ignorarLvli As ICollection(Of UInteger)) As List(Of String)
        Dim refs As New List(Of String)
        If formID = 0UI Then Return refs
        ' Las listas que el llamador da por bajadas no cuentan como referrers: se van en el mismo gesto.
        Dim lvliVivas = _leveledListDrafts
        If ignorarLvli IsNot Nothing AndAlso ignorarLvli.Count > 0 Then
            lvliVivas = _leveledListDrafts.Where(Function(d) d Is Nothing OrElse Not ignorarLvli.Contains(d.FormID)).ToList()
        End If

        ' ⛔ EL CENSO DE BORRADOR→BORRADOR VIVE EN `Borradores.CensarReferrers`, NO ACA. Dos razones, y las
        ' dos ya costaron un defecto:
        '   1) es LA MISMA ley que el remapeo de la promocion, y escrita como una segunda lista a mano ya
        '      habia DERIVADO -cubria dos de los CUATRO material swap del ARMA (MO2S/MO3S si, MO4S/MO5S no)
        '      aunque los cuatro botones del editor abren el mismo selector con los MSWP adentro-, o sea que
        '      decia «a este MSWP no lo apunta nadie» y dejaba borrar un borrador referenciado;
        '   2) adentro de un formulario NINGUN gate la puede correr (habria que construir un MainForm
        '      entero), asi que quedaba sin medir — y por ese hueco vivio el defecto de los picks sellados:
        '      el censo miraba SOLO el record y un ARMO apuntado solo por una realizacion sorteada salia
        '      «no lo referencia nadie». Alla el gate LLAMA al sujeto.
        refs.AddRange(Borradores.CensarReferrers(formID, _outfitDrafts, lvliVivas,
                                                 _armoDrafts, _armaDrafts, _mswpDrafts,
                                                 _hdptDrafts, _txstDrafts, _flstDrafts))

        ' Las asignaciones POR NPC se agregan ACA y no alla: no son de un borrador a otro sino de un NPC a
        ' un borrador, y necesitan el catalogo de presets y el resolvedor de nombres de esta ventana.
        For Each kv In _appliedPresets
            Dim p = kv.Value
            If p Is Nothing Then Continue For
            If p.SkinFormIDOverride.HasValue AndAlso p.SkinFormIDOverride.Value = formID Then
                refs.Add($"NPC skin — {GetRecordDisplayNameForEditor(kv.Key)}")
            End If
            If p.DefaultOutfitFormIDOverride.HasValue AndAlso p.DefaultOutfitFormIDOverride.Value = formID Then
                refs.Add($"NPC outfit — {GetRecordDisplayNameForEditor(kv.Key)}")
            End If
            ' ⛔⛔ EL ATUENDO DE DORMIR ES LA MISMA CLASE DE REFERENCIA QUE EL DE ARRIBA, y faltaba.
            ' `SleepOutfitFormIDOverride` apunta a un OTFT —que TIENE borrador— y PERSISTE AL .esp:
            ' `NpcRecordOverlay.vb:650-652` lo vuelca a `sr.SleepingOutfit` (NPC_\SOFT). Sin esta
            ' línea, «Delete draft» decía que nadie lo referenciaba, lo borraba, y el NPC se quedaba
            ' sin su atuendo de dormir en silencio. Es el mismo defecto que [rev-53] cerró para las
            ' head parts, en el campo de al lado.
            If p.SleepOutfitFormIDOverride.HasValue AndAlso p.SleepOutfitFormIDOverride.Value = formID Then
                refs.Add($"NPC sleep outfit — {GetRecordDisplayNameForEditor(kv.Key)}")
            End If
            ' ⛔⛔ Y LA TEXTURA DE CABEZA, por lo mismo: `HeadTextureFormIDOverride` apunta a un TXST,
            ' que tiene borrador desde la ola de head parts (20-sep). Lo escribe `EditFace_Form.vb:1193`
            ' y no es campo de record, así que `CensoDeReferencias.DeBorrador` NO lo ve: si no está
            ' acá, no está en ningún lado. Es la precondición para que un selector de TXST pueda
            ' ofrecer borradores sin dejar al preset apuntando a un 0xFF muerto.
            If p.HeadTextureFormIDOverride.HasValue AndAlso p.HeadTextureFormIDOverride.Value = formID Then
                refs.Add($"NPC head texture — {GetRecordDisplayNameForEditor(kv.Key)}")
            End If
            ' ⛔⛔ LAS HEAD PARTS ASIGNADAS FALTABAN, y es el MISMO defecto que el comentario de arriba
            ' dice que ya costó una vez: «el censo miraba SOLO el record y un ARMO apuntado sólo por una
            ' realización sorteada salía ‘no lo referencia nadie’». Reapareció por la puerta de al lado:
            ' un head part que el usuario le asignó a un NPC vive en `p.HeadPartFormIDs` (es donde lo
            ' guarda Edit Face), y este censo no lo miraba. Consecuencia: «Delete draft» decía que nadie
            ' lo referenciaba, lo borraba, y el NPC PERDÍA LA PARTE EN SILENCIO — la fase 1c la descarta
            ' porque la sede dejó de resolverla. Destruía trabajo del usuario. Lo levantó [rev-53].
            '   «¿Quién REFERENCIA el record?» no es «¿quién lo LLEVA PUESTO?»: las dos cuentan.
            If p.HeadPartFormIDs IsNot Nothing AndAlso p.HeadPartFormIDs.Contains(formID) Then
                refs.Add($"NPC head part — {GetRecordDisplayNameForEditor(kv.Key)}")
            End If
            ' ⛔ ESTA RAMA ESTÁ MUERTA POR FORMATO, y queda escrito que lo está. Un head part
            ' «suprimido» es uno que el preset SACÓ de la lista del NPC, así que por construcción el
            ' preset no lo referencia — está en el conjunto justamente porque NO lo lleva puesto.
            ' NO HAY CASO MEDIDO que la ejercite: no se está cubriendo un defecto observado.
            ' Se deja porque el conjunto es una lista de FormID como cualquier otra y el día que
            ' alguien la use para otra cosa (reponer, o una cascada) la referencia pasa a ser real;
            ' sacarla sería apostar a que eso no pasa. Lo que NO hace es cubrir algo hoy.
            If p.SuppressedRawHeadPartFormIDs IsNot Nothing AndAlso
               p.SuppressedRawHeadPartFormIDs.Contains(formID) Then
                refs.Add($"NPC suppressed head part — {GetRecordDisplayNameForEditor(kv.Key)}")
            End If
        Next
        Return refs
    End Function

    ''' <summary>La vista EFECTIVA por FormID, para quien pregunta que va a DIBUJAR el motor.
    ''' <para>⛔ Existe aparte de <see cref="GetParsedArmoForEditor"/> porque el criterio es la
    ''' PREGUNTA y no donde vive el codigo: `ArmaEditor_Form.CollectSkinPartMeshes` vive en un
    ''' editor y pregunta del render -que mallas de cuerpo tiene el actor que se esta viendo-.</para></summary>
    Friend Function GetParsedArmoEfectivoParaRender(formID As UInteger) As Canon.IArmo
        Return _ctx.GetParsedArmoEfectivo(formID)
    End Function

    ''' <summary>Draft-aware parsed ARMO view (real record OR draft) — expone el resolvedor del contexto de
    ''' render para que los conversores de override del editor de armaduras y su vista previa lean lo MISMO
    ''' que lee el render. Nothing cuando el FormID no es ni un ARMO real ni un borrador.
    ''' <para>CRUDO y no EFECTIVO: el editor muestra y escribe lo que el record DECLARA, no lo que hereda
    ''' de su plantilla. La vista efectiva es la otra puerta,
    ''' <see cref="GetParsedArmoEfectivoParaRender"/>.</para></summary>
    Friend Function GetParsedArmoForEditor(formID As UInteger) As Canon.IArmo
        Return _ctx.GetParsedArmoCrudo(formID)
    End Function

    ''' <summary>Draft-aware parsed ARMA view (real record OR draft). See <see cref="GetParsedArmoForEditor"/>.</summary>
    Friend Function GetParsedArmaForEditor(formID As UInteger) As Canon.IArma
        Return _ctx.GetParsedArma(formID)
    End Function

    ''' <summary>If <paramref name="fid"/> is a REAL (non-draft) MSWP record, build + register an OVERRIDE
    ''' <see cref="MswpDraft"/> seeded with its parsed substitutions (EditorID/TreeFolder + BNAM/SNAM/CNAM pairs)
    ''' so the "New / Edit MSWP…" button edits the EXISTING swap in place (same FormID) instead of opening a blank
    ''' one — a swap already saved into the plugin (or any load-order MSWP the field points at) shows up for
    ''' editing. Returns Nothing when <paramref name="fid"/> is 0, a draft sentinel, or does not resolve to an
    ''' MSWP; the caller then falls back to a fresh blank NEW draft. On Cancel the caller unregisters this draft,
    ''' reverting the field to referencing the real record.</summary>
    Friend Function BuildMswpOverrideDraftFromReal(fid As UInteger) As MswpDraft
        If fid = 0UI OrElse Borradores.EsFormIdDeBorrador(fid) Then Return Nothing
        Dim rec = _pluginManager.GetRecord(fid)
        If rec Is Nothing OrElse rec.Header.Signature <> "MSWP" Then Return Nothing
        ' El borrador trabaja sobre una COPIA del record: cancelar el editor tiene que dejar
        ' el original como estaba.
        Dim d = MswpDraft.Edicion(rec, _pluginManager)
        If d Is Nothing Then Return Nothing
        RegisterMswpDraft(d)
        Return d
    End Function

    ''' <summary>The master plugin manager (the record source) exposed for the ARMA Editor's
    ''' <see cref="FormIdPicker_Form"/> instances — it enumerates records of the allowed signatures
    ''' itself. Read-only handle; the editor never mutates loaded records.</summary>
    Friend ReadOnly Property PluginManagerForEditor As PluginManager
        Get
            Return _pluginManager
        End Get
    End Property

    ''' <summary>True if <paramref name="edid"/> is free for a new owned ARMO/ARMA/MSWP record: not used by
    ''' another draft (any kind) or any loaded record. EditorIDs are globally unique. Reuses the outfit-draft
    ''' check (which already covers OTFT/LVLI drafts + AllRecords) and adds the armor draft kinds.</summary>
    ''' <param name="exceptoEsteBorrador">El borrador que se está editando, para que su PROPIO EditorID no
    ''' se reporte como tomado por él mismo.
    ''' <para>⛔ SE PREGUNTA POR IDENTIDAD (<c>Is</c>), no porque el texto coincida. El llamador tenía el
    ''' atajo «si el EditorID no cambió, no consulto», y eso confunde «es el mío» con «se llama igual»:
    ''' un CLON hereda el EditorID de su fuente en el árbol, así que el texto coincidía, el chequeo no
    ''' corría, y quedaban dos borradores NUEVOS con el mismo EditorID. Al guardar, el desempate
    ''' (<c>MakeUniqueEditorId</c>) le pone <c>_2</c> a UNO de los dos según el orden de la lista —que el
    ''' volcado del preview reordena—, así que podía terminar renombrando el ORIGINAL y dejándole el
    ''' nombre bueno a la copia. Es la misma confusión que esta ola vino a cerrar en la reversión.</para>
    ''' <para>Nothing ⇒ no se exceptúa a nadie (es la pregunta cruda «¿está libre?»).</para></param>
    Friend Function IsRecordEditorIdAvailable(edid As String, exceptoEsteBorrador As Object) As Boolean
        If String.IsNullOrWhiteSpace(edid) Then Return False
        For Each d In _armoDrafts
            If d Is exceptoEsteBorrador Then Continue For
            If String.Equals(d.Record.EditorID, edid,
                             StringComparison.OrdinalIgnoreCase) Then Return False
        Next
        For Each d In _armaDrafts
            If d Is exceptoEsteBorrador Then Continue For
            If String.Equals(d.Record.EditorID, edid,
                             StringComparison.OrdinalIgnoreCase) Then Return False
        Next
        For Each d In _mswpDrafts
            If d Is exceptoEsteBorrador Then Continue For
            If String.Equals(d.Record.EditorID, edid, StringComparison.OrdinalIgnoreCase) Then Return False
        Next
        ' ⛔ LAS TRES CLASES DE LA OLA DE HEAD PARTS FALTABAN. No es un problema de costo — esto
        ' recorre listas de borradores, no el orden de carga — sino de CORRECCIÓN: dos head parts
        ' propios podían quedar con el MISMO EditorID y el chequeo no lo veía, y el EditorID es por
        ' donde el horneado indexa su mapa de shapes permitidos.
        For Each d In _hdptDrafts
            If d Is exceptoEsteBorrador Then Continue For
            If String.Equals(d.Record.EditorID, edid, StringComparison.OrdinalIgnoreCase) Then Return False
        Next
        For Each d In _txstDrafts
            If d Is exceptoEsteBorrador Then Continue For
            If String.Equals(d.Record.EditorID, edid, StringComparison.OrdinalIgnoreCase) Then Return False
        Next
        For Each d In _flstDrafts
            If d Is exceptoEsteBorrador Then Continue For
            If String.Equals(d.Record.EditorID, edid, StringComparison.OrdinalIgnoreCase) Then Return False
        Next
        Return IsOutfitEditorIdAvailable(edid)
    End Function

    ''' <summary>Display name for any record/draft FormID used in the Armor Editor combos (MSWP/TXST/RACE/ARMO).
    ''' Drafts → their EditorID; real records → EditorID/FullName; 0 → "(none)".</summary>
    Friend Function GetRecordDisplayNameForEditor(formID As UInteger) As String
        If formID = 0UI Then Return "(none)"
        Dim md = TryGetMswpDraft(formID)
        If md IsNot Nothing Then Return md.Record.EditorID & "  (new)"
        Dim ad = TryGetArmoDraft(formID)
        If ad IsNot Nothing Then Return If(Not String.IsNullOrEmpty(ad.Record.Name), ad.Record.Name,
                                           ad.Record.EditorID) & "  (new)"
        Dim aad = TryGetArmaDraft(formID)
        If aad IsNot Nothing Then Return aad.Record.EditorID & "  (new)"
        Dim rec = _pluginManager.GetRecord(formID)
        If rec Is Nothing Then Return formID.ToString("X8")
        Return If(Not String.IsNullOrEmpty(rec.EditorID), rec.EditorID, formID.ToString("X8"))
    End Function

    ''' <summary>La vista de un borrador de MSWP para el RENDER, o Nothing si <paramref name="fid"/> no
    ''' es un borrador de MSWP. Devuelve la FOTO —publicada por el productor en
    ''' <see cref="RegisterMswpDraft"/>— y cae al borrador vivo si todavía no hay foto.
    ''' <para>⛔ El docstring que estaba acá decía «deep-copies the substitution pairs so the render path
    ''' never mutates the draft» y el cuerpo devolvía <c>d.Record</c>: el árbol VIVO, que el hilo de UI
    ''' muta en cada commit del sub-editor de swaps mientras el del render lo recorre. O sea que la
    ''' línea que describía la protección era justamente la que faltaba, y quien la leyera daba el caso
    ''' por cubierto. Ahora la copia existe de verdad, y la hace <see cref="FotosDeBorrador(Of TVista)"/>.</para>
    ''' <para>ARMO/ARMA no necesitan su espejo de este método: el borrador YA ES la vista canónica
    ''' (<see cref="ArmoDraft.Record"/> / <see cref="ArmaDraft.Record"/> son <c>Canon.IArmo</c>/<c>Canon.IArma</c>
    ''' directo), así que sus resolvedores van a la foto sin sintetizar nada.</para></summary>
    Private Function BuildMswpDataFromDraft(fid As UInteger) As Canon.IMswp
        Return _fotosMswp.ParaRender(fid)
    End Function

    ''' <summary>Content signature of an MSWP DRAFT (EditorID + tree folder + every substitution) so an ARMA/ARMO
    ''' editor's preview KEY changes when the user EDITS a referenced material-swap draft. The draft's FormID
    ''' stays the same across an edit, so a FormID-only key would skip the re-render and the swap wouldn't show
    ''' until reopening. "" for a real record or a missing draft (a real MSWP can't be edited in-session).</summary>
    Friend Function GetMswpDraftSignature(fid As UInteger) As String
        Dim d = TryGetMswpDraft(fid)
        If d Is Nothing Then Return ""
        Dim sb As New System.Text.StringBuilder()
        sb.Append(d.Record.EditorID).Append("~"c).Append(If(d.Record.TreeFolder, ""))
        For Each s In d.Record.MaterialSubstitutions
            sb.Append("|"c).Append(If(s.SubstitutionOriginalMaterial, "")).Append(">"c).Append(If(s.SubstitutionReplacementMaterial, "")).
               Append("~"c).Append(If(s.SubstitutionTreeFolderObsolete, "")).
               Append(If(s.TieneIndiceDeColor(), "#" & s.SubstitutionColorRemappingIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), ""))
        Next
        Return sb.ToString()
    End Function

    ''' <summary>Allocate a fresh provisional FormID for ANY new draft (0xFF high byte + object
    ''' index ≥0x800, the FO4 new-record convention). The writer rewrites it to the real plugin
    ''' self-index FormID at save time.
    ''' <para>⛔ SEDE ÚNICA del contador, y el contador es UNO para las SIETE clases de borrador — por
    ''' eso no puede haber dos: si cada clase tuviera el suyo, dos borradores de clases distintas
    ''' nacerán con el MISMO FormID provisional y el que se guardara segundo pisaría la referencia del
    ''' primero. Hubo un envoltorio (`AllocateDraftFormIDForEditor`) que sólo reenviaba acá: se
    ''' eliminó.</para></summary>
    Friend Function AllocateDraftFormID() As UInteger
        Dim fid As UInteger = Borradores.FormIdAltoDeBorrador Or _nextDraftObjIndex
        _nextDraftObjIndex += 1UI
        Return fid
    End Function

    ''' <summary>Short source-plugin (esp/esm) name for a FormID, shown next to the ID in the Edit Outfit
    ''' lists and used by their filters. Not-yet-saved drafts → "(new)"; otherwise the originating plugin
    ''' via <see cref="PluginManager.GetOriginatingPluginName"/> (ESL-aware high-byte scheme).</summary>
    Friend Function GetOutfitPluginName(formID As UInteger) As String
        If Borradores.EsFormIdDeBorrador(formID) Then Return "(new)"
        Return If(_pluginManager.GetOriginatingPluginName(formID), "")
    End Function

    ''' <summary>Selectable ARMO items (armor/clothing pieces) for the Edit Outfit "Create" tab,
    ''' filtered by (race, gender): every ARMO that has a race-valid ARMA (<see cref="EquipResolver.ArmaMatchesRace"/>)
    ''' carrying a world mesh for the gender (male/female with the renderer's fallback). Returns
    ''' (FormID, DisplayName, SlotMask, Plugin). SlotMask is the effective slot footprint — the union of
    ''' <see cref="EquipResolver.ArmaGeometryMask"/> across the ARMO's race-valid addons (same per-addon choice the
    ''' render makes), so the conflict resolver sees exactly what the render does. Cached per (race, gender)
    ''' — the full ARMO+ARMA sweep is the costly part; ARMO/ARMA parses are globally cached so each record
    ''' is parsed once.</summary>
    Friend Function GetArmoItemCandidates(npcRaceFID As UInteger, isFemale As Boolean) As List(Of (FormID As UInteger, DisplayName As String, SlotMask As UInteger, Plugin As String))
        Dim cacheKey = (npcRaceFID, isFemale)
        Dim cached As List(Of (FormID As UInteger, DisplayName As String, SlotMask As UInteger, Plugin As String)) = Nothing
        If _armoItemCandidateCache.TryGetValue(cacheKey, cached) Then Return cached

        Dim outList As New List(Of (FormID As UInteger, DisplayName As String, SlotMask As UInteger, Plugin As String))
        ' Un solo contexto para todo el barrido: la cadena de razas del redirect RNAM se resuelve una vez.
        Dim eqCtx = EquipCtx(npcRaceFID, isFemale)
        Dim armoRecs = _pluginManager.GetRecordsOfType("ARMO")
        If armoRecs IsNot Nothing Then
            For Each rec In armoRecs
                If rec Is Nothing Then Continue For
                Dim armoFID = rec.Header.FormID
                Dim armo As Canon.IArmo
                Try
                    ' CRUDA: nombre para el catalogo. El footprint de la fila va por `eqCtx`.
                    armo = _ctx.GetParsedArmoCrudo(armoFID)
                Catch
                    Continue For
                End Try
                If armo Is Nothing Then Continue For
                ' El gate de power-armor (no ofrecer piezas de PA a una raza que no es de PA: montarían mal
                ' sin armazón) lo aplica la ley única y se reporta en PowerArmorRejected.
                ' Effective slot footprint, matching the render (CollectArmoCandidates): per addon take
                ' the ARMA's own BOD2 mask, falling back to the ARMO's only when the ARMA declares none, and
                ' UNION across every race-valid addon that has a mesh. The render builds one candidate per
                ' ARMA and feeds them all to EquipResolver; for the Create tab — one piece per ARMO —
                ' the union is the equivalent footprint, so two pieces overlapping on ANY slot conflict the
                ' same way they do in-game. (The old "ARMO BOD2 first, first ARMA only" path used a declared
                ' mask that can diverge from the ARMA's real slots, so same-slot pieces weren't eliminated.)
                Dim armoSlot = EquipResolver.BuildFootprint(armoFID, eqCtx)
                If armoSlot.Valid Then
                    Dim disp As String = If(Not String.IsNullOrEmpty(armo.Name), armo.Name,
                                            If(Not String.IsNullOrEmpty(armo.EditorID), armo.EditorID, armoFID.ToString("X8")))
                    outList.Add((armoFID, disp, armoSlot.OcclusionMask, GetOutfitPluginName(armoFID)))
                End If
            Next
        End If

        ' LVLI items — let the user add a leveled list as an outfit piece (it persists AS a leveled entry;
        ' the engine rolls at runtime, the editor previews a rerollable realization). Offered only for the
        ' leveled lists that outfits actually use (GetOutfitLeveledListFormIDs), and only when the list can
        ' produce >=1 race/gender-valid terminal. SlotMask = UNION of those terminals' effective masks (the
        ' footprint it could cover). The Type is derived at use time via IsLeveledItem (record signature).
        For Each lvliFID In GetOutfitLeveledListFormIDs()
            Dim lvliRec = _pluginManager.GetRecord(lvliFID)
            If lvliRec Is Nothing Then Continue For
            Dim unionMask As UInteger = 0UI
            Dim anyValid As Boolean = False
            For Each terminalFID In OutfitResolver.EnumerateItemTerminalArmos(lvliFID, _pluginManager)
                Dim tr = EquipResolver.BuildFootprint(terminalFID, eqCtx)
                If tr.Valid Then
                    anyValid = True
                    unionMask = unionMask Or tr.OcclusionMask
                End If
            Next
            If anyValid Then
                Dim disp As String = If(lvliRec.EditorID <> "", lvliRec.EditorID, lvliFID.ToString("X8"))
                outList.Add((lvliFID, disp, unionMask, GetOutfitPluginName(lvliFID)))
            End If
        Next

        outList = outList.OrderBy(Function(x) x.DisplayName, StringComparer.OrdinalIgnoreCase).ToList()
        _armoItemCandidateCache(cacheKey) = outList
        Return outList
    End Function

    ''' <summary>Like <see cref="GetArmoItemCandidates"/> but ALSO appends the author-built drafts — own LVLI
    ''' drafts ("[LVL]") AND dirty in-memory ARMO drafts ("(new)") — fresh on every call (not cached: they
    ''' change as the user builds them). The Edit Outfit picker uses this so own leveled lists are addable /
    ''' nestable and an unsaved armor piece can be dropped into an outfit before Save. Each draft's slot
    ''' footprint = UNION of <see cref="EquipResolver.BuildFootprint"/> over the terminals/addons it resolves to
    ''' (draft-aware: <see cref="EnumerateLeveledTerminalsAll"/> for LVLI, the draft ARMA children for ARMO).</summary>
    Friend Function GetArmoItemCandidatesWithDrafts(npcRaceFID As UInteger, isFemale As Boolean) As List(Of (FormID As UInteger, DisplayName As String, SlotMask As UInteger, Plugin As String))
        Dim baseList = GetArmoItemCandidates(npcRaceFID, isFemale)
        If _leveledListDrafts.Count = 0 AndAlso _armoDrafts.Count = 0 Then Return baseList
        Dim result As New List(Of (FormID As UInteger, DisplayName As String, SlotMask As UInteger, Plugin As String))(baseList)

        ' Own leveled-list drafts (addable as a leveled outfit piece / nestable into other LVLs).
        For Each d In _leveledListDrafts
            Dim unionMask As UInteger = 0UI
            For Each t In EnumerateLeveledTerminalsAll(d.FormID)
                unionMask = unionMask Or ArmoFootprintFor(t, npcRaceFID, isFemale).OcclusionMask
            Next
            ' ⛔ EL MISMO reemplazo por FormID que la rama de ARMO, tres bloques más abajo. Un borrador de
            ' OVERRIDE de una lista por nivel comparte el FormID del record real, que YA está en
            ' `baseList`: apilando en vez de reemplazar, el FormID aparecía DOS veces y el índice
            ' FormID→candidato (gana el primero) resolvía al real, o sea que el picker mostraba y
            ' resolvía la lista SIN editar mientras el usuario creía estar usando la suya.
            Dim entradaLvl = (d.FormID, d.Record.EditorID & "  [LVL]", unionMask, "(new)")
            Dim idxLvl = result.FindIndex(Function(x) x.FormID = d.FormID)
            If idxLvl >= 0 Then result(idxLvl) = entradaLvl Else result.Add(entradaLvl)
        Next

        ' Dirty ARMO drafts — an unsaved armor/clothing piece selectable as an outfit item. Filtered by the
        ' SAME race/gender rule the real candidates use: EquipResolver.BuildFootprint walks the draft's ARMA
        ' children (resolved via the now-draft-aware GetParsedArma) applying EquipResolver.ArmaMatchesRace + gender
        ' mesh presence, returning Valid only when at least one addon fits. Same power-armor gate too. The
        ' slot footprint is the union of those addons' geometry mask — exactly what the render resolves.
        For Each d In _armoDrafts
            If Not d.IsDirty Then Continue For
            ' El borrador ES la vista canónica: nada que sintetizar.
            Dim armo As Canon.IArmo = d.Record
            If armo Is Nothing Then Continue For
            Dim armoSlot = ArmoFootprintFor(d.FormID, npcRaceFID, isFemale)
            ' Mismo gate PA que los candidatos reales: la ley lo marca en el footprint.
            If armoSlot.PowerArmorRejected Then Continue For
            ' Own ARMO drafts are the user's OWN creations (few, hand-authored) — ALWAYS list them, even when no addon
            ' matches this NPC's race/gender (armoSlot.Valid=False). Hiding a just-created armor was the reported bug
            ' ("New armor doesn't show up"): a brand-new ARMO has no race-matching addon yet, so the old
            ' `If Not armoSlot.Valid Then Continue For` gate dropped it silently. Real vanilla candidates KEEP the race
            ' filter (thousands of records) — that gate lives in GetArmoItemCandidates and is untouched. For a not-valid
            ' draft the mask falls back to the ARMO's own BOD2 (EquipResolver.BuildFootprint) so it still occupies slots
            ' in the conflict resolver; the label flags WHY it may not render on this NPC.
            Dim newTag As String = If(armoSlot.Valid, "  (new)", "  (new · no addon for this race/gender)")
            Dim disp As String = If(Not String.IsNullOrEmpty(armo.Name), armo.Name,
                                    If(Not String.IsNullOrEmpty(armo.EditorID), armo.EditorID, d.FormID.ToString("X8")))
            ' An OVERRIDE draft shares the real record's FormID, which is already in baseList — REPLACE that
            ' entry in place so the FormID appears ONCE with the draft's (edited) name/slots. Appending instead
            ' would leave the stale real entry first, and the FormID→candidate index (first-wins) would shadow
            ' the draft — the outfit's selected piece would keep resolving to the OLD data. A NEW draft (its
            ' provisional FormID isn't in baseList) simply appends.
            Dim entry = (d.FormID, disp & newTag, armoSlot.OcclusionMask, "(new)")
            Dim existingIdx = result.FindIndex(Function(x) x.FormID = d.FormID)
            If existingIdx >= 0 Then result(existingIdx) = entry Else result.Add(entry)
        Next

        Return result
    End Function

    ''' <summary>El contexto con el que la app llama a la LEY ÚNICA de equip
    ''' (<see cref="EquipResolver"/>, FO4_Base_Library): resolvedores draft-aware, la cadena de razas del
    ''' redirect RNAM y el gate de power-armor, que son lo único que la librería no puede saber sola.
    ''' TODO cálculo de slots de armadura sale de acá — el render, el bake y los editores no vuelven a
    ''' recorrer armatures por su cuenta.</summary>
    Friend Function EquipCtx(npcRaceFID As UInteger, isFemale As Boolean) As EquipResolver.EquipContext
        Return _ctx.EquipCtx(npcRaceFID, isFemale)
    End Function

    ''' <summary>Footprint de un ARMO para (raza, género) por la ley única. Atajo sobre
    ''' <see cref="EquipResolver.BuildFootprint"/> con el contexto de <see cref="EquipCtx"/>.</summary>
    Friend Function ArmoFootprintFor(armoFid As UInteger, npcRaceFID As UInteger, isFemale As Boolean) As EquipResolver.ArmoFootprint
        Return EquipResolver.BuildFootprint(armoFid, EquipCtx(npcRaceFID, isFemale))
    End Function

    ''' <summary>Qué emite un ARMO sobre ESTE NPC según el COLECTOR — la respuesta completa, no una
    ''' derivada de los armatures. <c>Dibuja</c> incluye el carril de chunk-mount de OMOD; <c>Compite</c> es
    ''' el filtro exacto con el que el render arma su torneo de slots. Ver
    ''' <see cref="NpcMeshCollector.EmisionDeArmo"/>, que trae el porqué y el límite declarado.</summary>
    Friend Function EmisionDeArmo(armoFid As UInteger, state As NPCVisualState,
                                  Optional ctx As ObjectTemplateSelectorLaw.Contexto = Nothing) _
            As (Dibuja As Boolean, Compite As Boolean, EquipMask As UInteger,
                GeometryMask As UInteger, OcclusionMask As UInteger)
        ' pre-S7 paso 6d (user decision of 9-dic, pre_s7\decisiones_usuario.md:143): a garment without an election takes the one of the
        ' session's store (NpcStateResolver.EleccionDePrendaSinEleccion); if the stored one could no longer come out it is drawn again and
        ' the notice goes to the bar, as the view's (P6-2)
        Dim avisos As New List(Of String)
        Dim r = _meshCollector.EmisionDeArmo(armoFid, state, ctx, avisos)
        If avisos.Count > 0 Then SetStatus(String.Join(" | ", avisos))
        Return r
    End Function


    ''' <summary>Slot footprint of ANY outfit reference (ARMO or LVLI) for a race/gender — robust for references
    ''' OUTSIDE the (race-filtered, bounded) candidate universe, so the leveled-list drill-down can show real slots
    ''' for every LVLO entry instead of "(none)". LVLI → UNION of its terminals' effective masks (stable, not a
    ''' random sample); ARMO → its effective mask (addon union race-valid, falling back to BOD2). Draft-aware via
    ''' <see cref="_ctx"/>. Mirror of the slot computation in <see cref="GetArmoItemCandidatesWithDrafts"/>.</summary>
    Friend Function GetReferenceSlotMask(fid As UInteger, npcRaceFID As UInteger, isFemale As Boolean) As UInteger
        If fid = 0UI Then Return 0UI
        If IsLeveledItem(fid) Then
            Dim unionMask As UInteger = 0UI
            For Each t In EnumerateLeveledTerminalsAll(fid)
                unionMask = unionMask Or ArmoFootprintFor(t, npcRaceFID, isFemale).OcclusionMask
            Next
            Return unionMask
        End If
        Return ArmoFootprintFor(fid, npcRaceFID, isFemale).OcclusionMask
    End Function

    ''' <summary>The set of LVLI FormIDs referenced directly by any OTFT's INAM — i.e. the leveled lists that
    ''' outfits actually use. These are what the Create tab offers as addable leveled pieces (a bounded,
    ''' relevant set, instead of sweeping every LVLI in the load order). Cached once per load order.</summary>
    Private _outfitLeveledListCache As List(Of UInteger) = Nothing
    Private Function GetOutfitLeveledListFormIDs() As List(Of UInteger)
        If _outfitLeveledListCache IsNot Nothing Then Return _outfitLeveledListCache
        Dim seen As New HashSet(Of UInteger)
        Dim result As New List(Of UInteger)
        For Each otftFID In _outfitUniverse
            Dim rec = _pluginManager.GetRecord(otftFID)
            If rec Is Nothing OrElse rec.Header.Signature <> "OTFT" Then Continue For
            For Each itemFID In Canon.CanonRecords.Otft(rec, _pluginManager).Prendas()
                If seen.Add(itemFID) AndAlso IsLeveledItem(itemFID) Then result.Add(itemFID)
            Next
        Next
        _outfitLeveledListCache = result
        Return result
    End Function

    ''' <summary>Preview WYSIWYG del outfit: renderiza el NPC vestido con <paramref name="overrideValue"/>
    ''' en el host propio del picker usando EXACTAMENTE el pipeline del preview principal
    ''' (<see cref="RenderInHostAsync"/>); no hay resolver "liviano" aparte, así que lo que muestra el
    ''' picker es lo que produce el render.
    ''' <paramref name="overrideValue"/>: Nothing → respeta el DOFT crudo · Some(0) → desnudo · Some(fid) → OTFT.
    ''' El override es HOST-SCOPED: no toca <see cref="_appliedPresets"/>, así que navegar outfits no ensucia
    ''' el estado commiteado y Cancel no necesita restaurar nada.</summary>
    Friend Async Function PreviewOutfitInHostAsync(host As NpcRenderHost, npcFormID As UInteger, overrideValue As UInteger?) As Task
        If host Is Nothing Then Return
        host.OutfitPreviewActive = True
        host.OutfitPreviewOverride = overrideValue
        Await RenderInHostAsync(host, npcFormID)
    End Function

    ''' <summary>Render toggles for the Edit Outfit picker preview: FullBody baseline (every
    ''' morph/sculpt/body-weight stage ON so the outfit is judged against the real body), with gore read
    ''' from the user's global checkbox. Same baseline EditBody_Form uses for its embedded preview.</summary>
    Friend Function BuildOutfitPickerToggles() As RenderToggles
        Return RenderToggles.FullBody(CheckBoxRenderGore.Checked)
    End Function

    ''' <summary>Remove an in-memory outfit draft (by FormID). Used by the Edit Outfit picker to drop the
    ''' throwaway preview draft (<see cref="OutfitDraft.PreviewDraftFormID"/>) it registers while the
    ''' user assembles a Create-tab outfit, so it never leaks into Browse / the save set.</summary>
    Friend Sub UnregisterOutfitDraft(formID As UInteger)
        ' La foto va CON el borrador, y en el orden que pone `BajarConFoto`: mismo gesto que las otras cuatro.
        BajarConFoto(_outfitDrafts, _fotosOtft, formID, Function(x) x.FormID)
    End Sub

    ''' <summary>Resolve an outfit FormID to its INAM item list — the entries AS AUTHORED (ARMO **or LVLI**
    ''' FormIDs), NOT sampled. A draft → its ItemFormIDs; a real OTFT → its parsed INAM. Used by the Create
    ''' tab's Override pre-fill so a leveled entry stays a leveled piece (not flattened to one realization).</summary>
    Friend Function ResolveOutfitItemList(fid As UInteger) As List(Of UInteger)
        If fid = 0UI Then Return New List(Of UInteger)
        Dim draft = TryGetOutfitDraft(fid)
        If draft IsNot Nothing Then Return New List(Of UInteger)(draft.Prendas())
        Dim rec = _pluginManager.GetRecord(fid)
        If rec Is Nothing OrElse rec.Header.Signature <> "OTFT" Then Return New List(Of UInteger)
        Return New List(Of UInteger)(Canon.CanonRecords.Otft(rec, _pluginManager).Prendas())
    End Function

    ''' <summary>True if <paramref name="fid"/> is a leveled item list — a real LVLI record OR an author-built
    ''' LVLI draft (which lives outside the PluginManager, so GetRecord wouldn't see it).</summary>
    Friend Function IsLeveledItem(fid As UInteger) As Boolean
        If fid = 0UI Then Return False
        If IsOwnLeveledDraft(fid) Then Return True
        Dim rec = _pluginManager.GetRecord(fid)
        Return rec IsNot Nothing AndAlso rec.Header.Signature = "LVLI"
    End Function

    ''' <summary>El ARMO TERMINAL de una cadena TNAM, viendo también los borradores. Es el MISMO
    ''' resolvedor que usa el carril por nivel (la librería lo llama con este mismo delegado), para que la
    ''' pieza directa y la que sale de una lista contesten con una sola ley.</summary>
    Friend Function TerminalDeArmoConBorradores(armoFid As UInteger) As UInteger
        Return OutfitResolver.ResolveTerminalArmorFormID(armoFid, _pluginManager,
                                                         AddressOf ArmoDraftParaRender)
    End Function

    ''' <summary>Deja que el sorteador de la librería vea también las listas por nivel que
    ''' todavía son borradores y no están en ningún archivo.
    ''' <para>El borrador YA ES su record, así que no hay nada que adaptar: se devuelve tal cual — una
    ''' copia campo por campo arriesga que un campo olvidado haga que el sorteo de un borrador se
    ''' comporte distinto al de una lista real.</para></summary>
    Private Function ResolveLeveledDraftView(formID As UInteger) As Canon.ILvli
        ' ⛔ La FOTO, no la lista viva: esto lo recorre el hilo de fondo (el muestreo y el enumerador
        ' determinista salen de `BuildOutfitComboEntries`, que corre adentro de `Task.Run`) mientras el de
        ' UI agrega, saca y edita listas por nivel.
        Return _fotosLvli.ParaRender(formID)
    End Function


    ''' <summary>Un sorteo de un item por nivel CON las keywords que cada terminal heredó del encadenado
    ''' de LLKC.
    ''' <para>⛔ El sampler de la librería SIEMPRE las devolvió; acá se tiraban en el <c>.Select</c>, y
    ''' por eso el camino del borrador resolvía las combinaciones OBTS con el contexto VACÍO. Con contexto
    ''' vacío sólo aplicaban las <c>Default</c> (pre-S7 paso 6: el selector, <c>ObjectTemplateSelectorLaw</c>, lee el contexto de la
    ''' cadena de LVLI de cada pick, <c>OutfitArmorPick.Camino</c>): una prenda
    ''' multi-variante se dibujaba con su modelo por defecto mientras era borrador y con el que le toca
    ''' después de guardarla. No es una regla nueva — es la que ya usa el camino del OTFT real
    ''' (<c>SampleOutfitWithKeywords</c>); acá se dejaba de usar.</para></summary>
    Friend Function SampleLeveledPicks(fid As UInteger) As List(Of OutfitArmorPick)
        ' ⛔ Los DOS resolvedores: el de listas por nivel y el de ARMO. Sin el segundo, un ARMO propio
        ' adentro de una lista propia se perdía con warning «missing» — el borrador no está en ningún
        ' archivo. `ArmoDraftParaRender` es el mismo que consulta el render (foto primero).
        ' rev6-36 (diseno §3.6): the leveled item of a draft is drawn with the law, at the session's List level (N = the player's, P36-1)
        ' and on the session's generator; stable until its Reroll (the draft caches it)
        Return OutfitResolver.SampleItemWithKeywords(fid, _pluginManager, NpcStateResolver.Generador, NpcStateResolver.NivelDeLaSesion,
                                                     leveledResolver:=AddressOf ResolveLeveledDraftView,
                                                     armoResolver:=AddressOf ArmoDraftParaRender)
    End Function

    ''' <summary>Determinista: TODOS los ARMO terminales que una lista por nivel puede producir —reales
    ''' Y borradores propios—, para el footprint de slots de la lista de candidatos. Por el único
    ''' enumerador de la librería, con LOS DOS resolvedores inyectados: el de listas por nivel y el de
    ''' ARMO. <para>⛔ El «or own draft» del texto anterior era falso hasta que se enhebró el segundo:
    ''' sin él, un ARMO propio adentro de una lista propia se perdía en ESTE camino —el determinista, el
    ''' que decide la marca «no aplica»— aunque el muestreo sí lo viera.</para></summary>
    Friend Function EnumerateLeveledTerminalsAll(fid As UInteger) As List(Of UInteger)
        ' ⛔ Los DOS resolvedores también acá: este es el camino DETERMINISTA —el que decide la marca
        ' «no aplica» y el footprint de la fila— y sin el de ARMO perdía el borrador propio, así que la
        ' fila lo tachaba mientras el preview lo dibujaba.
        Return OutfitResolver.EnumerateItemTerminalArmos(fid, _pluginManager,
                                                        leveledResolver:=AddressOf ResolveLeveledDraftView,
                                                        armoResolver:=AddressOf ArmoDraftParaRender)
    End Function

    ''' <summary>True if adding <paramref name="itemFid"/> into the own leveled list <paramref name="lvlFid"/>
    ''' would create a cycle — the item IS the list, or the item already contains the list (directly or
    ''' transitively, e.g. lvl1→lvl2→lvl1). Blocks "Add to lvl" cycles. (Runtime resolution is
    ''' already cycle-safe via visited sets; this stops the user authoring one in the first place.)
    ''' <para>⛔ El «item es un LVL PROPIO» que decía esta línea era un agujero heredado, y se cerró al
    ''' delegar: una lista VANILLA puede contener el FormID de un borrador de OVERRIDE —que conserva el real—
    ''' así que meterla adentro de ese borrador SÍ cierra un ciclo, y antes pasaba. Ver
    ''' <see cref="ElSorteoDependeDe"/>.</para></summary>
    Friend Function WouldCreateLeveledCycle(lvlFid As UInteger, itemFid As UInteger) As Boolean
        ' Meter `itemFid` adentro de `lvlFid` cierra un ciclo exactamente cuando el sorteo de `itemFid` YA
        ' pasa por `lvlFid`. Es la MISMA alcanzabilidad que decide a quién hay que re-sortear cuando esa
        ' lista cambia, así que es UNA función y no dos recorridos que puedan divergir.
        Return ElSorteoDependeDe(itemFid, lvlFid)
    End Function

    ''' <summary>¿El sorteo de <paramref name="piezaFid"/> puede pasar por <paramref name="listaFid"/>? — o sea
    ''' ES esa lista, o es un borrador de lista propio que la contiene directa o transitivamente
    ''' (lvlA→lvlB→lvlC).
    '''
    ''' <para>⛔ ES LA DEPENDENCIA DEL SORTEO, y quien edita el CONTENIDO de una lista por nivel tiene que
    ''' volver a sortear TODO lo que dé True acá y NADA MÁS. Las dos mitades importan: re-sortear de menos deja
    ''' filas con el sorteo VIEJO —sin la entrada recién agregada— y <c>CommitCreate</c> las vuelca así;
    ''' re-sortear de más le pisa al usuario el Reroll que eligió en una lista que no tiene nada que ver.</para>
    '''
    ''' <para>⛔ <b>EL RECORRIDO ES EL MISMO QUE EL DEL SORTEO, ESLABÓN POR ESLABÓN.</b> Acá había escrito
    ''' que «un LVLI REAL no puede referenciar un borrador propio, así que la recursión sólo baja por
    ''' borradores», y <b>es FALSO</b>: eso vale para un borrador NUEVO (FormID 0xFF, que no existe en ningún
    ''' archivo) pero NO para uno de OVERRIDE — <see cref="BuildLeveledOverrideDraftFromReal"/> lo registra
    ''' con el FormID <b>REAL</b> del record, así que una LVLI vanilla que ya contenía esa lista sigue
    ''' nombrándola y ahora esa referencia resuelve al borrador. Y el sorteo la sigue:
    ''' <c>OutfitResolver.ResolveLeveled</c> consulta el resolvedor de borradores ANTES del record <b>en cada
    ''' anidada</b>, no sólo en la raíz.</para>
    ''' <para>Lo que costaba el error: A vanilla ⊃ B vanilla, las dos como piezas del atuendo; «Override LVL»
    ''' sobre B y «Add to lvl» en B ⇒ A no se re-sorteaba y se quedaba con la realización vieja, sin la
    ''' entrada recién agregada — exactamente la mitad «de menos» que esta función existe para cerrar. Por eso
    ''' baja por <b>toda</b> lista por nivel, borrador o real, y por la MISMA puerta que el sampler
    ''' (<see cref="VistaDeListaPorNivel"/>): dos recorridos distintos para la misma pregunta vuelven a
    ''' divergir.</para>
    ''' <para>El <c>HashSet</c> corta los ciclos —el árbol puede traer uno de antes, y ahora además se
    ''' recorren records reales— y hace que cada nodo se visite una vez.</para>
    ''' <para>⛔ Y por eso el recorrido NO vive acá: es <c>OutfitResolver.ItemReachesLeveledList</c>, pegado
    ''' al sampler y compartiendo su <c>ResolveLeveled</c>. Adentro de la ventana principal ningún gate lo
    ''' podía correr —el testigo es C44-P6— y era, además, un segundo recorrido de la misma pregunta.</para></summary>
    Friend Function ElSorteoDependeDe(piezaFid As UInteger, listaFid As UInteger) As Boolean
        If piezaFid = listaFid Then Return True
        ' ⛔ EL RECORRIDO ES EL DEL SAMPLER, no una copia: `OutfitResolver.ItemReachesLeveledList` comparte
        ' `ResolveLeveled` con el muestreo, y se le pasa EL MISMO resolvedor de borradores que
        ' `SampleLeveledRealization`. Así la dependencia y el sorteo no pueden opinar distinto.
        Return OutfitResolver.ItemReachesLeveledList(piezaFid, listaFid, _pluginManager,
                                                     AddressOf ResolveLeveledDraftView)
    End Function


    ''' <summary>Los picks de un borrador de atuendo: cada ARMO con las keywords que heredó del LLKC.
    ''' Es el ÚNICO recorrido del borrador; la lista de ARMO y el mapa de keywords son dos proyecciones
    ''' de esto y por construcción no pueden discrepar.</summary>
    Private Function ResolveDraftPicks(draft As OutfitDraft) As List(Of OutfitArmorPick)
        If draft Is Nothing Then Return New List(Of OutfitArmorPick)
        ' La ley del sellado vive con el dato: ver `OutfitDraft.PicksSellados`. Acá sólo se le pasa el
        ' predicado, que depende del orden de carga y el borrador no conoce.
        Return draft.PicksSellados(AddressOf IsLeveledItem, AddressOf TerminalDeArmoConBorradores)
    End Function

    ''' <summary>Las DOS proyecciones del borrador —la lista de ARMO y su mapa de caminos (el contexto de cada uno)— de UNA sola
    ''' pasada y con UN solo dedup.
    ''' <para>⛔ Eran dos funciones que recorrían lo mismo por separado, cada una con su propia copia de
    ''' la regla «gana la PRIMERA aparición». Mientras coincidieran, bien; el día que una cambiara, la
    ''' lista de ARMO y su contexto se separaban y el render resolvía las combinaciones OBTS de una
    ''' prenda con las keywords de otra. Acá no pueden discrepar: salen del mismo recorrido y del mismo
    ''' diccionario.</para></summary>
    Friend Function ProyeccionesDelBorrador(draft As OutfitDraft) _
            As (Armos As List(Of UInteger), Caminos As Dictionary(Of UInteger, CaminoDeLvli))
        Dim armos As New List(Of UInteger)
        Dim vistos As New HashSet(Of UInteger)
        Dim caminos As New Dictionary(Of UInteger, CaminoDeLvli)
        For Each pick In ResolveDraftPicks(draft)
            If pick Is Nothing OrElse Not vistos.Add(pick.ArmoFormID) Then Continue For
            armos.Add(pick.ArmoFormID)
            If pick.Camino.Listas.Count > 0 Then caminos(pick.ArmoFormID) = pick.Camino
        Next
        Return (armos, caminos)
    End Function

    ''' <summary>pre-S7 paso 6 (rev6-13): the chain of each sampled ARMO that came through LVLI (the first pick of an ARMO wins, as the
    ''' dedup above).</summary>
    Private Shared Function CaminosDe(picks As IEnumerable(Of OutfitArmorPick)) As Dictionary(Of UInteger, CaminoDeLvli)
        Dim r As New Dictionary(Of UInteger, CaminoDeLvli)
        For Each p In picks
            If p IsNot Nothing AndAlso p.Camino.Listas.Count > 0 AndAlso Not r.ContainsKey(p.ArmoFormID) Then r(p.ArmoFormID) = p.Camino
        Next
        Return r
    End Function


    ''' <summary>Reroll an LVLI item's cached realization (clear it so the next resolve re-samples). Pass 0
    ''' to reroll ALL leveled items in the draft.
    ''' <para>⛔ Con <paramref name="lvliFid"/>: limpia TODAS las posiciones cuya prenda sea esa lista, no
    ''' «la» posición. Si el INAM la trae dos veces son dos sorteos independientes, y «volvé a sortear esta
    ''' lista» es la orden de re-sortear los dos — quedarse con uno dejaría medio atuendo con el sorteo
    ''' viejo. (El overload con FormID no tiene llamadores hoy: el único llamador, el re-muestreo del
    ''' preview del árbol, pide TODAS.)</para></summary>
    Friend Sub RerollDraftLeveled(draft As OutfitDraft, Optional lvliFid As UInteger = 0UI)
        If draft Is Nothing Then Return
        ' ⛔ RE-SELLA, no sólo limpia. Corre en el hilo de UI, y el camino de lectura (`ResolveDraftPicks`)
        ' ya no muestrea: dejar la posición en Nothing y disparar el render lo haría tirar. El sorteo
        ' nuevo se hace ACA, que es donde el usuario lo pidió.
        Dim prendas = draft.Prendas()
        For i = 0 To prendas.Count - 1
            If lvliFid <> 0UI AndAlso prendas(i) <> lvliFid Then Continue For
            If IsLeveledItem(prendas(i)) Then
                draft.PonerRealizacionEn(i, SampleLeveledPicks(prendas(i)))
            Else
                draft.PonerRealizacionEn(i, Nothing)
            End If
        Next
        ' ⛔ SELLAR Y PUBLICAR SON UN GESTO. Esto re-sella y NO re-registra, asi que sin esta linea la foto
        ' quedaba con el sorteo VIEJO y el hilo de fondo dibujaba el anterior. Que esten juntos es la
        ' leccion: separados, el productor que re-sella se olvida de publicar — y este era el caso.
        _fotosOtft.Publicar(draft.FormID, draft)
    End Sub


    ''' <summary>Sample ONE realization of an LVLI for the Edit Outfit picker: the terminal ARMO FormIDs +
    ''' their UNION effective slot mask (for the piece's display/conflict, approach A — the LVLI behaves as
    ''' its current sample). Called on Add and Reroll; the result is cached on the piece/draft so the preview
    ''' is stable between renders. The draft persists the LVLI FormID, not this realization.</summary>
    Friend Function SampleLeveledRealization(lvliFid As UInteger, npcRaceFID As UInteger, isFemale As Boolean) As (Picks As List(Of OutfitArmorPick), SlotMask As UInteger)
        ' Devuelve los PICKS y no los FormID pelados: el selector cachea esto en la pieza y de ahí pasa al
        ' borrador, y las keywords del LLKC tienen que sobrevivir el viaje entero o el render resuelve las
        ' combinaciones OBTS con el contexto vacío.
        Dim picks = SampleLeveledPicks(lvliFid)
        Dim mask As UInteger = 0UI
        For Each pk In picks
            mask = mask Or ArmoFootprintFor(pk.ArmoFormID, npcRaceFID, isFemale).OcclusionMask
        Next
        Return (picks, mask)
    End Function

    ''' <summary>Register a newly created/edited outfit draft so the render (TryGetOutfitDraft), the
    ''' Browse list (GetOutfitCandidates) and the Save flow can see it. Replaces any existing draft
    ''' with the same FormID (re-edit).</summary>
    Friend Sub RegisterOutfitDraft(d As OutfitDraft)
        If d Is Nothing Then Return
        ' ⛔ QUIEN SELLA, PUBLICA — y por eso se publica al ENTRAR ACA, DESPUES de que el productor sello.
        ' El que llama ya volco las piezas con sus realizaciones (`VolcarPiezasEn`), asi que la foto sale
        ' del borrador COMPLETO. Publicar antes de sellar dejaria al hilo de fondo viendo un borrador a
        ' medio sellar, que es justo lo que la ley del sellado vino a impedir. Que la foto salga ANTES que
        ' la lista -adentro de `RegistrarConFoto`- es OTRA ley y no la contradice: el sellado ya paso.
        RegistrarConFoto(_outfitDrafts, _fotosOtft, d, d.FormID, d, Function(x) x.FormID)
    End Sub

    ''' <summary>Re-publica la foto de un borrador de ARMA que ACABA de mutarse, sin tocar el registro.
    ''' <para>⛔ Encontrado barriendo las otras dos clases de foto con el mismo criterio:
    ''' <c>ArmaEditor_Form.OnAddRace</c> y <c>OnRemoveRace</c> mutan el borrador VIVO y sólo refrescan su
    ''' lista — sin re-registrar. MEDIDO: hoy el camino es LATENTE, no alcanzable, porque
    ''' <c>RenderPreviewAsync</c> siempre pasa por <c>CommitProtegido</c> → <see cref="RegisterArmaDraft"/>
    ''' y ése republica. Se cablea igual para que la ley valga pareja y no dependa de que ese repintado
    ''' siga estando: si mañana alguien saca ese re-registro, el render leería la foto anterior.</para>
    ''' <para>Publicación PURA: <see cref="RegisterArmaDraft"/> hace Remove+Add sobre
    ''' <c>_armaDrafts</c> y eso REORDENA la lista que el guardado emite, o sea mueve el FormID que le
    ''' toca a cada ARMA nueva en el ESP. Agregar una raza no puede mover bytes del archivo.</para></summary>
    Friend Sub PublicarBorradorDeArma(d As ArmaDraft)
        If d Is Nothing Then Return
        _fotosArma.Publicar(d.FormID, d.Record)
    End Sub

    ''' <summary>Vuelve a poner el borrador de lista por nivel <paramref name="d"/> EN SU LUGAR y republica
    ''' su foto: la reversión de un editor que se canceló, con el gesto de
    ''' <c>ArmaEditor_Form.RevertOrDiscardCurrentDraft</c> —re-registrar el snapshot de apertura— pero SIN
    ''' su Remove+Add.
    ''' <para>⛔ EN SU LUGAR, y no <see cref="RegisterLeveledListDraft"/>: ése hace Remove+Add, o sea manda
    ''' el borrador AL FINAL de <c>_leveledListDrafts</c>, y ese orden es el que decide qué FormID le toca a
    ''' cada lista NUEVA en el .esp. Revertir un cancelado no puede mover bytes del archivo del usuario —
    ''' es la misma razón por la que <see cref="PublicarBorradorDeLista"/> no re-registra—. Si no estaba en
    ''' la lista se agrega: no puede quedar un borrador con foto y sin registro.</para></summary>
    Friend Sub RestaurarBorradorDeLista(d As LeveledListDraft)
        If d Is Nothing Then Return
        ' La FOTO primero, igual que `RegistrarConFoto`: el fondo no puede ver la entrada nueva sin foto.
        _fotosLvli.Publicar(d.FormID, d.Record)
        Dim i = _leveledListDrafts.FindIndex(Function(x) x.FormID = d.FormID)
        If i >= 0 Then _leveledListDrafts(i) = d Else _leveledListDrafts.Add(d)
    End Sub

    ''' <summary>Baja un borrador de lista por nivel: lo saca del registro Y retira su FOTO — el par
    ''' publicar/retirar de siempre.
    ''' <para>⛔ No existía, y su ausencia rompía un contrato ESCRITO:
    ''' <see cref="BuildLeveledOverrideDraftFromReal"/> registra al toque y dice que el llamador lo quita
    ''' al cancelar. Sin esta puerta no había con qué, así que una lista sucia sobrevivía al Cancel y se
    ''' guardaba aunque nada la referenciara.</para></summary>
    Friend Sub UnregisterLeveledListDraft(formID As UInteger)
        BajarConFoto(_leveledListDrafts, _fotosLvli, formID, Function(x) x.FormID)
    End Sub

    ''' <summary>Re-publica la foto de un borrador de lista por nivel que ACABA de mutarse, sin tocar el
    ''' registro.
    ''' <para>⛔ QUIEN MUTA, PUBLICA. Las lecturas del muestreo y del enumerador determinista van a la
    ''' FOTO, así que una edición sobre el borrador VIVO que no la republique deja al sorteo leyendo el
    ''' árbol anterior: crear una lista vacía, agregarle una armadura y re-sortear seguía dando vacío.</para>
    ''' <para>⛔ Es publicación PURA y no un re-registro: <see cref="RegisterLeveledListDraft"/> hace
    ''' Remove+Add sobre <c>_leveledListDrafts</c> y eso REORDENA la lista que el guardado emite —o sea,
    ''' cambia qué FormID le toca a cada lista nueva en el ESP—. Editar una entrada no puede mover bytes
    ''' del archivo del usuario.</para></summary>
    Friend Sub PublicarBorradorDeLista(d As LeveledListDraft)
        If d Is Nothing Then Return
        _fotosLvli.Publicar(d.FormID, d.Record)
    End Sub

    ''' <summary>Register/replace an author-built leveled list (LVLI draft). Seen by the candidate list,
    ''' the draft-aware resolver and the Save flow.</summary>
    Friend Sub RegisterLeveledListDraft(d As LeveledListDraft)
        If d Is Nothing Then Return
        ' El productor publica, y en el MISMO orden que las otras cuatro clases.
        RegistrarConFoto(_leveledListDrafts, _fotosLvli, d, d.FormID, d.Record, Function(x) x.FormID)
    End Sub

    ''' <summary>If <paramref name="fid"/> is a REAL (non-draft) LVLI record, build + register an OVERRIDE
    ''' <see cref="LeveledListDraft"/> seeded with its parsed header (EditorID/flags/ChanceNone/MaxCount) and its
    ''' LVLO entries (each RefFormID is the parser's already-resolved GLOBAL FormID), so "Override LVL…" edits the
    ''' EXISTING list in place (same FormID) instead of authoring a blank one. Mirrors
    ''' <see cref="BuildMswpOverrideDraftFromReal"/>. Returns Nothing when <paramref name="fid"/> is 0, a draft
    ''' sentinel, or does not resolve to an LVLI; the caller then falls back to a fresh NEW draft. If an override
    ''' draft for this FormID already exists it is returned as-is (don't clobber in-progress edits). On Cancel the
    ''' caller unregisters this draft with <see cref="UnregisterLeveledListDraft"/>, reverting the field to
    ''' referencing the real record — el selector rastrea las que promovió ÉL y las baja al cerrar sin OK; las
    ''' que ya estaban no son suyas y no las toca.</summary>
    Friend Function BuildLeveledOverrideDraftFromReal(fid As UInteger) As LeveledListDraft
        If fid = 0UI OrElse Borradores.EsFormIdDeBorrador(fid) Then Return Nothing
        Dim already = TryGetLeveledListDraft(fid)
        If already IsNot Nothing Then Return already
        ' ⛔ UNA SOLA CONSTRUCCIÓN. `LeveledListEditor_Form.OverridePristino` arma exactamente este
        ' borrador —copia del record, `IsModified = False`— y es TAMBIÉN el `construirBase` de la toma,
        ' así que NO puede registrar ni devolver el borrador vivo: eso es lo propio de ESTA puerta y por
        ' eso va acá afuera. Con dos construcciones distintas bastaba que una pusiera `IsModified` y la
        ' otra no para que el mismo record abriera SUCIO según por dónde entrara.
        Dim d = LeveledListEditor_Form.OverridePristino(fid, _pluginManager)
        If d Is Nothing Then Return Nothing
        RegisterLeveledListDraft(d)
        Return d
    End Function

    ''' <summary>Los borradores de lista por nivel de esta sesión.
    ''' <para>⛔ FALTABA, y era la Única de las OCHO clases con borrador sin su enumerador — las otras
    ''' siete lo tienen. Por eso no había forma de listar «las mías» para una LVLI: el único acceso era
    ''' por FormID, uno a uno.</para></summary>
    Friend Function LeveledListDrafts() As List(Of LeveledListDraft)
        Return _leveledListDrafts.Where(Function(d) d IsNot Nothing).ToList()
    End Function

    ''' <summary>The in-memory LVLI draft for <paramref name="formID"/>, or Nothing.</summary>
    Friend Function TryGetLeveledListDraft(formID As UInteger) As LeveledListDraft
        If formID = 0UI Then Return Nothing
        For Each d In _leveledListDrafts
            If d.FormID = formID Then Return d
        Next
        Return Nothing
    End Function

    ''' <summary>True if <paramref name="formID"/> is an author-built LVLI draft (own, not a vanilla/loaded
    ''' record). Drives the "Add to lvl" enable (only own leveled lists can be edited).
    ''' <para>⛔ LA FOTO Y NADA MÁS. Este predicado lo consulta <see cref="IsLeveledItem"/>, que el hilo de
    ''' FONDO cruza —el muestreo y el enumerador determinista salen de <c>BuildOutfitComboEntries</c>,
    ''' adentro de <c>Task.Run</c>— mientras el de UI agrega, saca y edita listas.
    ''' <see cref="TryGetLeveledListDraft"/> recorre <c>_leveledListDrafts</c> VIVO: un <c>List</c> que
    ''' muta bajo un <c>For Each</c> tira <c>InvalidOperationException</c> en el hilo del render.</para>
    ''' <para>La PRESENCIA de la foto contesta la pregunta entera, y es exacta —no una aproximación—
    ''' porque <see cref="RegistrarConFoto"/> publica ANTES de tocar la lista y <c>Publicar</c> tira si el
    ''' clon falla: todo borrador registrado tiene foto, siempre. Hubo una versión intermedia que
    ''' preguntaba por la foto y CAÍA a la lista viva si no había; esa caída era la carrera entera, porque
    ''' el caso más común —un FormID que no es borrador— la tomaba SIEMPRE.</para></summary>
    Friend Function IsOwnLeveledDraft(formID As UInteger) As Boolean
        Return _fotosLvli.TieneFoto(formID)
    End Function

    ''' <summary>True if <paramref name="edid"/> is NOT already used by any loaded record or existing
    ''' draft (case-insensitive). Used by the Create tab to validate a new outfit's EditorID before
    ''' committing. O(N) over AllRecords — called on commit, not per keystroke.</summary>
    Friend Function IsOutfitEditorIdAvailable(edid As String) As Boolean
        If String.IsNullOrWhiteSpace(edid) Then Return False
        For Each d In _outfitDrafts
            If d.FormID = OutfitDraft.PreviewDraftFormID Then Continue For   ' throwaway picker-preview draft
            If String.Equals(d.Record.EditorID, edid,
                             StringComparison.OrdinalIgnoreCase) Then Return False
        Next
        For Each kvp In _pluginManager.AllRecords
            Dim rec = kvp.Value
            If rec Is Nothing Then Continue For
            If String.Equals(rec.EditorID, edid, StringComparison.OrdinalIgnoreCase) Then Return False
        Next
        Return True
    End Function

    ''' <summary>True if <paramref name="edid"/> is free for a new author-built LVLI: not used by another
    ''' leveled draft, an outfit draft, or any loaded record (EditorIDs are globally unique).</summary>
    Friend Function IsLeveledEditorIdAvailable(edid As String) As Boolean
        If String.IsNullOrWhiteSpace(edid) Then Return False
        For Each d In _leveledListDrafts
            If String.Equals(d.Record.EditorID, edid,
                             StringComparison.OrdinalIgnoreCase) Then Return False
        Next
        Return IsOutfitEditorIdAvailable(edid)
    End Function

    ''' <summary>Discover and parse F4SE LooksMenu skin templates from on-disk JSONs. Mirrors
    ''' f4ee/SkinInterface.cpp:461-488 (LoadSkinMods) — iterates every plugin's
    ''' Data\F4SE\Plugins\F4EE\Skin\&lt;pluginName&gt;\skin.json plus Data\F4SE\Plugins\F4EE\Skin\Loose\*.json.
    ''' Form identifiers in the JSON ("PluginFile|FORMID") are resolved against the plugin manager
    ''' so unresolved templates are skipped silently (LM does the same).</summary>
    Private Sub BuildLmSkinTemplateCache()
        InstalarCatalogoDePlantillasDePiel(LmSkinTemplateLoader.BuildCache(_dataPath, _pluginManager))
    End Sub

    Private Sub InstalarCatalogoDePlantillasDePiel(lista As IEnumerable(Of LmSkinTemplate))
        _lmSkinTemplates.Clear()
        _lmSkinTemplates.AddRange(lista)
        ' ⛔⛔ EL DELEGADO SE ARMA ACA, DESPUES del `AddRange`, y no en cada busqueda: `Resolvedor`
        ' COPIA la lista al construirse, asi que armarlo antes daria una foto vacia y armarlo por llamada
        ' copia el catalogo entero cada vez que alguien resuelve un id.
        ' ⛔ Este es el UNICO lugar que muta `_lmSkinTemplates`, asi que la foto no queda rancia: cada
        ' recarga del catalogo rearma el delegado.
        _resolverLmSkin = LmSkinTemplateLoader.Resolvedor(_lmSkinTemplates)
    End Sub

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 14, rev-35): instala un catalogo de plantillas de piel LM por la MISMA sede que
    ''' la carga (<see cref="InstalarCatalogoDePlantillasDePiel"/>). El Data del corpus FO4 no trae ninguna plantilla
    ''' (`F4SE\Plugins\F4EE\Skin` sin `skin.json`, medido 15-sep), asi que el testigo de Paste la siembra.</summary>
    Friend Sub InstalarPlantillasDePielParaArnes(lista As IEnumerable(Of LmSkinTemplate))
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.InstalarPlantillasDePielParaArnes")
        InstalarCatalogoDePlantillasDePiel(lista)
    End Sub
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 14, rev-35): el snapshot de Copy Look (`BuildPresetFromState`) de un estado.</summary>
    ''' <summary>Harness hook: build the LooksMenu overlay template cache the form builds at load (the harness
    ''' constructs the form without showing it).</summary>
    Friend Sub CargarPlantillasDeOverlayParaArnes()
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.CargarPlantillasDeOverlayParaArnes")
        BuildOverlayTemplateCache()
    End Sub
#End If

#If DEBUG Then
    Friend Function CopiarLookParaArnes(state As NPCVisualState) As LooksmenuLoader.LooksmenuPreset
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.CopiarLookParaArnes")
        Return BuildPresetFromState(state)
    End Function
#End If

#If DEBUG Then
    ''' <summary>Harness hook: el trabajo que el render de la app hace en su <c>PostTextureUploadAction</c> —el tinte
    ''' de cara en vivo (FO4 compose, SSE facetint y pliegue)—, con el MISMO resolver. El arnés llama
    ''' <c>RenderShapes</c> directo y sin esto el facetint no se compone nunca: una paridad medida ahí no mide nada.</summary>
    Friend Sub AplicarTinteDeCaraParaArnes(state As NPCVisualState, renderData As PreviewResolutionResult, host As NpcRenderHost)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.AplicarTinteDeCaraParaArnes")
        _faceTintResolver.ApplyFaceTintOverlay(state, renderData, host)
    End Sub

    ''' <summary>Harness hook (cait_crucifijo rv-67): el plan que arma el render de la app para <paramref name="variante"/> - el colector, los
    ''' esqueletos por ARMA y el SkeletonResolver de la peticion (BuildRenderPlan), con la version de peticion vigente -, para que el arnes
    ''' dibuje el NPC con su esqueleto como la app (RenderShapes(Request)) y no con el esqueleto vacio de RenderShapes(Shapes). Datos Nothing
    ''' cuando la peticion quedo vieja o el plan no da datos.</summary>
    Friend Function PlanDeRenderParaArnes(variante As PreviewVariantDefinition, host As NpcRenderHost, state As NPCVisualState) As (Datos As PreviewResolutionResult, Request As RenderRequest)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.PlanDeRenderParaArnes")
        Dim plan = BuildRenderPlan(variante, host, state, _previewRequestVersion)
        If plan Is Nothing OrElse plan.RenderData Is Nothing Then Return (Nothing, Nothing)
        Return (plan.RenderData, plan.Request)
    End Function
#End If

    ''' <summary>Build the LM body-overlay ("tattoo") template cache: <c>LoadOverlayMods</c> over the plugins this session
    ''' loaded, in the engine's <c>ForEachMod</c> order — full plugins in load order, then light plugins (Utilities.cpp:288-299)
    ''' — then the Loose folder (<see cref="OverlayTemplateCache.LoadOverlayMods"/>).</summary>
    Private Sub BuildOverlayTemplateCache()
        _overlayTemplates.Clear()
        If String.IsNullOrEmpty(_dataPath) Then Return
        Dim full = _pluginManager.Plugins.Where(Function(pl) Not pl.IsESL).Select(Function(pl) pl.FileName)
        Dim light = _pluginManager.Plugins.Where(Function(pl) pl.IsESL).Select(Function(pl) pl.FileName)
        _overlayTemplates.LoadOverlayMods(full.Concat(light), _dataPath)
    End Sub

    ''' <summary>Templates for one gender, in LooksMenu's list order (sort, then name as bytes — ScaleformNatives.cpp:388-394).
    ''' Female NPC → the female map, male → the male one (OverlayInterface.cpp:1084).</summary>
    Friend Function GetOverlayTemplateCandidates(isFemale As Boolean) As List(Of OverlayTemplate)
        Return _overlayTemplates.Candidates(isFemale)
    End Function

    ''' <summary>The ids installed for one gender, compared like the engine (<see cref="F4eeFixedStringComparer"/>).</summary>
    Friend Function GetOverlayTemplateIds(isFemale As Boolean) As HashSet(Of String)
        Return _overlayTemplates.KnownIds(isFemale)
    End Function

    ''' <summary>Resolve an overlay template by id within the matching gender map. Nothing if the id isn't loaded for that
    ''' gender — caller treats that as "this overlay contributes no layer" (engine parity: <c>GetTemplateByName</c> returns
    ''' null and <c>ForEachOverlayBySlot</c> simply skips it, OverlayInterface.cpp:443-448).</summary>
    Private Function ResolveOverlayTemplate(id As String, isFemale As Boolean) As OverlayTemplate
        Return _overlayTemplates.Resolve(id, isFemale)
    End Function

    ''' <summary>Friend wrapper exposing <see cref="ResolveOverlayTemplate"/> at Friend scope, mirroring
    ''' <see cref="ResolveLmSkinTemplate_Friend"/> — lets the Phase 4 editor reuse the same resolver.</summary>
    Friend Function ResolveOverlayTemplate_Friend(id As String, isFemale As Boolean) As OverlayTemplate
        Return ResolveOverlayTemplate(id, isFemale)
    End Function

    ''' <summary>Classify NPCs:
    ''' - _directlyPlacedNPCFormIDs: NPCs placed in CELLs via ACHR records (unique characters).
    ''' - _npcsInGameWorld: All NPCs in game (placed + LVLN encounters).
    ''' - _npcsUsedAsTemplates: NPCs referenced as TPLT/TPTA source by other NPCs.
    ''' - _finalLVLNFormIDs: Top-level LVLNs not nested inside another LVLN.
    ''' A "template only" NPC is one used as template but never placed or in any LVLN.</summary>
    Private Sub BuildNPCClassification()
        _directlyPlacedNPCFormIDs.Clear()
        _npcsInGameWorld.Clear()
        _npcsUsedAsTemplates.Clear()
        _finalLVLNFormIDs.Clear()
        _lvlnDataCache.Clear()
        _lvlnLeavesCache.Clear()
        ' pre-S7 paso 6d: a new load order draws the garments without an election again (the session's store, NpcStateResolver)
        NpcStateResolver.ResortearPrendasSinEleccion()
        _npcSearchableCache.Clear()
        _npcDisplayLabelCache.Clear()
        _npcSortKeyCache.Clear()
        _npcHeredaAparienciaCache.Clear()

        ' Collect NPCs placed in the world (ACHR records from CELL/WRLD groups)
        Dim placedNPCs = _pluginManager.GetPlacedNPCFormIDs()
        _directlyPlacedNPCFormIDs.UnionWith(placedNPCs)
        _npcsInGameWorld.UnionWith(placedNPCs)

        ' Parse and cache all LVLN records; track which LVLNs are nested inside others
        Dim nestedLVLNFormIDs As New HashSet(Of UInteger)()
        Dim allLVLNRecords = _pluginManager.GetRecordsOfType("LVLN")

        ' ParseLVLN pasó a LANZAR ante un MODS malformado (el gate game-aware de Material Swap vs Alternate
        ' Textures). Sin este Catch, UN solo LVLN roto —un plugin mal mergeado, uno editado a mano— impedía
        ' construir la lista de NPC entera. Un record roto no puede costar la sesión: se saltea, se cuenta y se
        ' nombra, igual que el bulk parse de NPC_ de más arriba.
        Dim lvlnFailures As Integer = 0
        Dim lvlnFirstFailure As String = ""
        For Each rec In allLVLNRecords
            Dim lvln = NpcTemplateHelpers.TryAbrirLvlnTolerante(rec, _pluginManager)
            If lvln Is Nothing Then
                lvlnFailures += 1
                If lvlnFirstFailure = "" Then _
                    lvlnFirstFailure = $"{rec.SourcePluginName}:{rec.Header.FormID:X8}"
                Continue For
            End If
            _lvlnDataCache(lvln.FormID) = lvln

            For Each entry In lvln.LeveledListEntries
                If entry.LeveledListEntryNPC = 0UI Then Continue For
                Dim entryRec = _pluginManager.GetRecord(entry.LeveledListEntryNPC)
                If entryRec IsNot Nothing AndAlso entryRec.Header.Signature = "LVLN" Then
                    nestedLVLNFormIDs.Add(entry.LeveledListEntryNPC)
                End If
            Next
        Next

        If lvlnFailures > 0 Then
            Dim nL = lvlnFailures, firstL = lvlnFirstFailure
            Logger.LogLazy(Function() $"[LOAD] {nL} LVLN record(s) could not be parsed and were skipped " &
                                      $"(their leveled lists are absent from the NPC classification). First: {firstL}")
            ' Mismo motivo que el aviso de NPC_ (logger apagado en Release) y misma mecánica (hilo de fondo).
            _pendingLoadWarnings.Add(
                $"{nL} leveled NPC list(s) could not be parsed and were skipped — the NPCs they spawn are not " &
                "classified as encounter spawns." & vbCrLf & "First: " & firstL)
        End If

        ' Final LVLNs = all LVLNs that are NOT referenced as entries inside another LVLN
        For Each lvlnFormID In _lvlnDataCache.Keys
            If Not nestedLVLNFormIDs.Contains(lvlnFormID) Then
                _finalLVLNFormIDs.Add(lvlnFormID)
            End If
        Next
        _finalLVLNFormIDs.Sort(Function(a, b)
                                   Dim lvlnA = _lvlnDataCache(a)
                                   Dim lvlnB = _lvlnDataCache(b)
                                   Return String.Compare(lvlnA.EditorID, lvlnB.EditorID, StringComparison.OrdinalIgnoreCase)
                               End Function)

        ' Las hojas de cada LVLN (seccion 2) y los NPC de encuentro ("en el juego"), por LA SEDE de "las hojas de una lista"
        ' (`NpcTemplateHelpers.EntradasDelRegistro`): sin repetir, en el orden del archivo, con su guarda de ciclos.
        ' ⛔ 1-oct-2026 (unificacion, decision del usuario, rev-NM-09): antes habia DOS recorridos propios aca
        ' (`ComputeAndCacheLVLNLeaves`, que dejaba repetidas, y `CollectNPCsFromLVLNRecursive`). A/B medido
        ' (`TemplateMaterializeProbe --ab-hojas-seccion2`): mismo conjunto en todas las LVLN y mismo orden en las finales
        ' (las unicas que lee la seccion 2), la misma poblacion; solo se van las filas repetidas de la seccion 2 (SSE 83
        ' listas / 757 filas, FO4 29 / 96).
        ' ⛔ Sin memo (aud-B-02): cada LVLN se pide UNA vez, y la vieja reusaba sub-listas entre raices con resultados
        ' PARCIALES en los ciclos. Costo medido de la clasificacion ("caches" del estado de carga, una carga por muestra):
        ' SSE antes 1734 ms, despues 1641 / 1901 / 2183 ms; FO4 antes 1450 ms, despues 1045 / 1141 / 1554 ms -- la
        ' diferencia queda dentro del ruido entre cargas.
        ' Se lee de `_lvlnDataCache`, NO del record: la cache ya excluye los LVLN que no parsearon, y re-abrirlos volvia a
        ' pasar el MISMO record roto por el parser.
        Dim abrirDeLaCache = Function(f As UInteger) As Canon.ILvln
                                 Dim l As Canon.ILvln = Nothing
                                 Return If(_lvlnDataCache.TryGetValue(f, l), l, Nothing)
                             End Function
        For Each lvlnFid In _lvlnDataCache.Keys.ToList()
            Dim hojas = NpcTemplateHelpers.EntradasDelRegistro(lvlnFid, _pluginManager, abrirDeLaCache)
            _lvlnLeavesCache(lvlnFid) = hojas
            _npcsInGameWorld.UnionWith(hojas)
        Next

        ' Scan all NPCs to find which are used as template sources.
        ' El TPLT se lee UNA vez por NPC: leerlo tres veces son tres resoluciones de ruta para el
        ' mismo campo, por cada NPC del orden de carga.
        For Each npc In _allNPCs
            Dim tplt = npc.Record.Plantilla()
            If tplt <> 0UI Then
                Dim rec = _pluginManager.GetRecord(tplt)
                If rec IsNot Nothing AndAlso rec.Header.Signature = "NPC_" Then
                    _npcsUsedAsTemplates.Add(tplt)
                End If
            End If
            For Each actor In npc.Record.ActoresDePlantilla()
                Dim rec = _pluginManager.GetRecord(actor)
                If rec IsNot Nothing AndAlso rec.Header.Signature = "NPC_" Then
                    _npcsUsedAsTemplates.Add(actor)
                End If
            Next
        Next

        ' DIAGNOSTIC (LogLazy, one-shot per load): the NPCs Section 1 hides from the ESP-madre list
        ' because they inherit their appearance via a template (NpcInheritsVisualAppearance). Pick one
        ' of the "placed+inheriting" entries to open in CK and study how to "un-inherit" it — the basis
        ' for the deferred promote-inherited→own path. The summary also counts the whole in-game
        ' inheriting population (mostly LVLN encounters, which section 2 still shows). Guarded because
        ' the scan exists only to feed the log.
        If Logger.Enabled Then
            Dim inheritingInWorld = 0
            Dim placedInheriting = 0
            For Each kv In _ctx.NpcCache
                Dim npc = kv.Value
                If npc Is Nothing OrElse Not _npcsInGameWorld.Contains(npc.FormID) Then Continue For
                If Not NpcTemplateHelpers.NpcInheritsVisualAppearance(npc) Then Continue For
                inheritingInWorld += 1
                If _directlyPlacedNPCFormIDs.Contains(npc.FormID) Then
                    placedInheriting += 1
                    Dim n = npc
                    Logger.LogLazy(Function() $"[SECTION1-DISCARD] placed+inheriting (hidden from ESP-madre) " &
                                              $"FormID=0x{n.FormID:X8} '{NpcManagerFormat.DescribeNpc(n)}' plugin='{n.PluginName}' " &
                                              $"templateFlags=0x{n.Record.ConfigurationTemplateFlags:X4} " &
                                              $"useTraits={NpcTemplateHelpers.HasTemplateFlag(n.Record.ConfigurationTemplateFlags, NPC_TemplateCategory.Traits)} " &
                                              $"useModelAnim={NpcTemplateHelpers.HasTemplateFlag(n.Record.ConfigurationTemplateFlags, NPC_TemplateCategory.ModelAnimation)} " &
                                              $"TPLT=0x{n.Record.Plantilla():X8}")
                End If
            Next
            Dim totalInWorld = inheritingInWorld
            Dim totalPlaced = placedInheriting
            Logger.LogLazy(Function() $"[SECTION1-DISCARD] summary: {totalPlaced} placed+inheriting (detailed above), " &
                                      $"{totalInWorld} in-game NPCs inherit appearance total (the rest are LVLN encounters, still listed under section 2)")
        End If

    End Sub

    ''' <summary>True if this NPC is only used as a template source and never placed in the world or in any LVLN.</summary>
    Private Function IsTemplateOnly(npc As NPC_Data) As Boolean
        If npc Is Nothing Then Return False
        Return _npcsUsedAsTemplates.Contains(npc.FormID) AndAlso Not _npcsInGameWorld.Contains(npc.FormID)
    End Function

    ''' <summary>True if the NPC matches the currently-enabled Section 1 category filters.
    ''' Additive union: the NPC shows if it matches ANY ticked category. The four flags are read
    ''' once by the caller (PopulateNPCTree), not per-NPC. Categories:
    ''' Unique faces = in-world AND own appearance; Generic = in-world AND inherits appearance;
    ''' Template bases = used as a TPLT/TPTA source; Unused = not in-world and not a template source.
    ''' CharGen face presets (ACBS bit 0x04) land under Unused too — NOT excluded: excluding them hides
    ''' vanilla's preset sets (30 FO4 / 200 SSE, measured) but also any mod whose plugin only ships
    ''' chargen presets, which would then list zero editable NPCs.</summary>
    Private Function NpcMatchesCategoryFilter(n As NPC_Data, showUnique As Boolean, showGeneric As Boolean,
                                              showTemplate As Boolean, showUnused As Boolean) As Boolean
        Dim inWorld = _npcsInGameWorld.Contains(n.FormID)
        Dim ownFace = Not HeredaApariencia(n)
        If showUnique AndAlso inWorld AndAlso ownFace Then Return True
        If showGeneric AndAlso inWorld AndAlso Not ownFace Then Return True
        If showTemplate AndAlso _npcsUsedAsTemplates.Contains(n.FormID) Then Return True
        If showUnused AndAlso Not inWorld AndAlso Not _npcsUsedAsTemplates.Contains(n.FormID) Then Return True
        Return False
    End Function

    ''' <summary>Check if this NPC has any LVLN in its direct TPLT or TPTA references.
    ''' These NPCs produce different results each time they're resolved (different face, gender, etc).</summary>
    Private Function NpcHasLeveledTemplates(npc As NPC_Data) As Boolean
        If npc Is Nothing OrElse npc.Record.ConfigurationTemplateFlags = 0US Then Return False

        ' Check TPLT
        If npc.Record.Plantilla() <> 0UI Then
            Dim rec = _pluginManager.GetRecord(npc.Record.Plantilla())
            If rec IsNot Nothing AndAlso rec.Header.Signature = "LVLN" Then Return True
        End If

        ' Check TPTA entries
        For Each actor In npc.Record.ActoresDePlantilla()
            Dim rec = _pluginManager.GetRecord(actor)
            If rec IsNot Nothing AndAlso rec.Header.Signature = "LVLN" Then Return True
        Next

        Return False
    End Function

    ''' <summary>Ancho (en dígitos) del prefijo de orden de carga de los nodos raíz: el que pida la posición
    ''' más alta del load order cargado, con piso 3. Con 300 plugins da [000]..[299]; pasando los 1001 pasa a
    ''' [0000] (los ESL cuentan en el mismo cupo, así que es alcanzable), y si después bajan, vuelve a 3.
    ''' <para>Que sea variable NO puede mezclar anchos en pantalla, y está VERIFICADO, no asumido: dentro de
    ''' UNA sola pasada de <see cref="PopulateNPCTree"/> hay exactamente un <c>modelo.Limpiar()</c>, dos
    ''' <c>modelo.AgregarRaiz</c> (Sección 1 y Sección 2) y dos asignaciones a <c>.Texto</c> de un nodo raíz —
    ''' los cinco dentro de esa misma pasada, que arranca borrando el árbol entero. No hay camino incremental
    ''' que agregue o reetiquete un nodo de plugin sin repoblar todo, así que el árbol se repinta ENTERO con
    ''' el ancho de esta lectura: o todo en 3 dígitos o todo en 4, nunca mezclado.</para>
    ''' <para>Por eso se lee UNA vez acá y viaja como parámetro hasta <see cref="LoadOrderPrefix"/>: si cada
    ''' nodo lo recalculara, un save que monta un plugin nuevo y cruza el umbral EN MEDIO del repoblado sí
    ''' dejaría media lista con un ancho y media con otro.</para></summary>
    Private Function LoadOrderTagWidth() As Integer
        Dim n = If(_pluginManager Is Nothing, 0, _pluginManager.LoadedPluginCount)
        Return Math.Max(3, Math.Max(0, n - 1).ToString().Length)
    End Function

    ''' <summary>Clave de orden del árbol: la posición EFECTIVA del plugin (la del merge real, no la línea del
    ''' Plugins.txt). Los que no están cargados —el grupo "Unknown", o uno excluido por masters faltantes—
    ''' devuelven <see cref="Integer.MaxValue"/> para caer al final en vez de encabezar la lista.</summary>
    Private Function LoadOrderSortKey(pluginName As String) As Integer
        Dim pos = If(_pluginManager Is Nothing, -1, _pluginManager.GetLoadOrderPosition(pluginName))
        Return If(pos < 0, Integer.MaxValue, pos)
    End Function


    ''' <summary>Prefijo "[00042] " de una fila de plugin, con <paramref name="width"/> dígitos y cero a
    ''' la izquierda. Plugin no cargado → "[?????] " del MISMO ancho, así la alineación no se rompe.
    ''' <para>Es SÓLO texto de la fila. El nombre del plugin se sigue leyendo de la CLAVE de la fila
    ''' ("PLUGIN_&lt;nombre&gt;"), nunca del texto — ver <see cref="SelectedPluginForFomodExport"/>.</para></summary>
    Private Function LoadOrderPrefix(pluginName As String, width As Integer) As String
        Dim pos = If(_pluginManager Is Nothing, -1, _pluginManager.GetLoadOrderPosition(pluginName))
        If pos < 0 Then Return "[" & New String("?"c, width) & "] "
        Return "[" & pos.ToString().PadLeft(width, "0"c) & "] "
    End Function

    ''' <summary>Rehace el árbol de NPC según el filtro y las casillas de categoría.
    '''
    ''' <para>Arma un MODELO (<see cref="ModeloDeArbol"/>) y no nodos de Win32. Es todo el cambio de costo:
    ''' un <c>TreeNode</c> es un ítem del control con su handle —7.000 de ellos costaban ~1.960 ms entre
    ''' alta y baja, o sea eso en CADA tecla del buscador— mientras que una <see cref="FilaDeArbol"/> es un
    ''' objeto chico. El control materializa sólo las ~30 filas que se ven.</para>
    '''
    ''' <para>Lo que se muestra NO cambia: mismas dos secciones, mismo orden, mismas cuentas en las
    ''' cabeceras y la misma regla de expansión —los grupos se abren sólo cuando hay filtro o "sólo
    ''' cambiados", así que al arrancar se ve el nivel de plugin y nada más—. Con una lista virtual
    ''' expandir es gratis, así que esa regla se conserva por fidelidad y no por costo.</para></summary>
    Private Sub PopulateNPCTree(Optional filter As String = "")
        If InvokeRequired Then
            Invoke(Sub() PopulateNPCTree(filter))
            Return
        End If
        ' F1-H7 (§2.10.8): the filter asked for is the one the tree is built with when the load ends; with the load running the
        ' universe belongs to the load's thread and nothing of it is read here (the cold path RebuildTreeModelCache below and the
        ' enumeration of _allNPCs were the race, «Collection was modified»). Every reader of the universe counts its entry while the load
        ' runs (UniversoDeLaCarga, Debug; this one after the mark) and EstadoAbGate [carga-con-ui] requires 0.
        _ultimoFiltroPedido = If(filter, "")
#If DEBUG Then
        ' EstadoAbGate [carga-con-ui]'s directed mutant: without the mark (the race of before F1-H7).
        If CargaEnCurso AndAlso Not NpcGateMutant.Activo("carga-sin-dueno") Then Return
#Else
        If CargaEnCurso Then Return
#End If
        UniversoDeLaCarga.Tocado("MainForm.PopulateNPCTree")
        If IsNothing(_ctx) Then Return

        If (_ctx.NpcCache Is Nothing OrElse _ctx.NpcCache.Count = 0) AndAlso _allNPCs.Count > 0 Then
            RebuildTreeModelCache()
        End If

        ' NO-OP PATH. NpcFilterQuery.Parse hands back the input VERBATIM as FreeText when the text
        ' carries no `facet:value` token, so `normalizedFilter` here is byte-identical to the old
        ' `If(filter, "").Trim()` and every downstream comparison is the one that always ran. Only a
        ' query with facets builds `advIndex` — and only then does anything read a referenced record.
        ' El gate de esa afirmación es Tools/NpcFilterGate; tiene que seguir en verde.
        Dim query = NpcFilterQuery.Parse(filter)
        Dim normalizedFilter = query.FreeText.Trim()
        Dim advTerms = query.Terms
        Dim advIndex As NpcFilterIndex = If(advTerms.Length > 0, EnsureFilterIndex(), Nothing)
        If advIndex IsNot Nothing Then advIndex.FollowTemplates = query.FollowTemplates

        Dim filterActive As Boolean = normalizedFilter.Length > 0 OrElse advTerms.Length > 0
        Dim onlyChanged As Boolean = CheckBoxOnlyChanged IsNot Nothing AndAlso CheckBoxOnlyChanged.Checked
        Dim showUnique As Boolean = CheckBoxCatUnique Is Nothing OrElse CheckBoxCatUnique.Checked
        Dim showGeneric As Boolean = CheckBoxCatGeneric IsNot Nothing AndAlso CheckBoxCatGeneric.Checked
        Dim showTemplate As Boolean = CheckBoxCatTemplate IsNot Nothing AndAlso CheckBoxCatTemplate.Checked
        Dim showUnused As Boolean = CheckBoxCatUnused IsNot Nothing AndAlso CheckBoxCatUnused.Checked

        Dim loadOrderWidth As Integer = LoadOrderTagWidth()
        ' Los grupos se abren solos SÓLO con filtro o con "sólo cambiados", igual que antes: al arrancar
        ' se ve el nivel de plugin y los NPC quedan adentro.
        Dim abrirGrupos As Boolean = filterActive OrElse onlyChanged

        Dim swArbol = System.Diagnostics.Stopwatch.StartNew()
        Dim modelo = TreeViewNPCs.Modelo
        ' ⛔ QUÉ GRUPOS ESTABAN ABIERTOS, ANTES DE DESTRUIRLOS. `Limpiar()` se lleva las filas y con
        ' ellas su `Expandida`; sin esto, repoblar CIERRA el árbol entero. Antes casi no se notaba
        ' porque repoblar era raro; ahora el editor y el Save repueblan siempre, y el usuario perdía
        ' toda su navegación en cada OK.
        ' ⛔ SE RECORRE EL ÁRBOL, NO LO VISIBLE. `AplanarDesde` (NpcTreeModel.vb:148-154) hace
        ' `If Not fila.Expandida Then Return` ANTES de bajar, así que un nodo expandido DENTRO de un
        ' ancestro colapsado no está en `Visibles` y su estado se perdía en cada repoblado sin filtro
        ' (con filtro no se nota: `abrirGrupos` los abre igual). MEDIDO: un LVLN abierto dentro de un
        ' grupo de plugin cerrado salía VACÍO de acá. Es el mismo motivo por el que `ModeloDeArbol.Indexar`
        ' recorre el árbol entero: el índice describe el ÁRBOL, la expansión sólo decide qué se dibuja.
        ' Costo medido del recorrido completo: 0,137 ms sobre 7.260 filas.
        Dim abiertosAntes As New HashSet(Of String)(StringComparer.Ordinal)
        RecolectarExpandidas(modelo.Raices, abiertosAntes)
        modelo.Limpiar()

        ' === Sección 1: NPC agrupados por plugin ===
        ' Qué NPC entran lo deciden las casillas de categoría (Unique / Generic / Template bases /
        ' Unused), en unión aditiva: un NPC aparece si cae en ALGUNA de las tildadas. El default —sólo
        ' "Unique faces"— reproduce el comportamiento previo. Un NPC con apariencia propia alcanzable
        ' desde un LVLN aparece EN LAS DOS secciones, que es la regla del producto.
        Dim pluginSectionNpcs = _allNPCs.
            Where(Function(n) NpcMatchesCategoryFilter(n, showUnique, showGeneric, showTemplate, showUnused) AndAlso
                               (Not onlyChanged OrElse _dirtyNpcs.Contains(n.FormID)) AndAlso
                               (normalizedFilter.Length = 0 OrElse MatchesNpcFilter(n, Nothing, normalizedFilter)) AndAlso
                               (advIndex Is Nothing OrElse advIndex.MatchesAll(n, advTerms))).
            GroupBy(Function(n) If(n.PluginName, "Unknown")).
            OrderBy(Function(g) LoadOrderSortKey(g.Key)).
            ThenBy(Function(g) g.Key, StringComparer.OrdinalIgnoreCase)

        For Each pluginGroup In pluginSectionNpcs
            Dim grupo As FilaDeArbol = Nothing
            Dim matchCount = 0

            ' SIN OrderBy: `_allNPCs` ya viene ordenado por `ClaveDeOrden` (ver OrdenarNpcs) y `GroupBy`
            ' conserva el orden de la fuente dentro de cada grupo.
            For Each npc In pluginGroup
                If grupo Is Nothing Then
                    grupo = modelo.AgregarRaiz(New FilaDeArbol(TipoDeFila.GrupoDePlugin,
                                                               $"PLUGIN_{pluginGroup.Key}",
                                                               pluginGroup.Key, 0, Nothing))
                End If
                grupo.Agregar(New FilaDeArbol(TipoDeFila.Npc, $"NPC_{npc.FormID:X8}",
                                              EtiquetaDeNpc(npc), 1, npc))
                matchCount += 1
            Next

            If grupo IsNot Nothing Then
                grupo.Texto = $"{LoadOrderPrefix(pluginGroup.Key, loadOrderWidth)}{pluginGroup.Key} ({matchCount})"
                grupo.Expandida = abrirGrupos OrElse abiertosAntes.Contains(grupo.Clave)
            End If
        Next

        ' === Sección 2: leveled lists finales (encuentros) ===
        ' Cada LVLN cuelga con sus NPC hoja como hijos (recursión aplanada vía CollectLVLNLeafNpcIds).
        ' SIN dedup: un NPC puede aparecer bajo CADA LVLN que lo lista — regla del usuario, sirve para
        ' ver qué LVLNs enrolan al mismo NPC.
        If _finalLVLNFormIDs.Count > 0 Then
            Dim value As Canon.ILvln = Nothing
            Dim visibleLvlns As New List(Of (FormID As UInteger,
                                             Record As PluginRecord,
                                             Data As Canon.ILvln,
                                             VisibleLeaves As List(Of NPC_Data)))

            For Each fid In _finalLVLNFormIDs
                Dim rec = _pluginManager.GetRecord(fid)
                Dim lvln = If(_lvlnDataCache.TryGetValue(fid, value), value, Nothing)
                If rec Is Nothing OrElse lvln Is Nothing Then Continue For

                Dim visibleLeaves As List(Of NPC_Data) = Nothing
                If onlyChanged OrElse filterActive Then
                    visibleLeaves = New List(Of NPC_Data)
                    Dim leaves As List(Of UInteger) = Nothing
                    If Not _lvlnLeavesCache.TryGetValue(fid, leaves) Then leaves = New List(Of UInteger)

                    For Each leafFid In leaves
                        Dim leafNpc As NPC_Data = Nothing
                        If Not _ctx.NpcCache.TryGetValue(leafFid, leafNpc) Then Continue For
                        If onlyChanged AndAlso Not _dirtyNpcs.Contains(leafFid) Then Continue For
                        If normalizedFilter.Length > 0 AndAlso Not MatchesNpcFilter(leafNpc, Nothing, normalizedFilter) Then Continue For
                        If advIndex IsNot Nothing AndAlso Not advIndex.MatchesAll(leafNpc, advTerms) Then Continue For
                        visibleLeaves.Add(leafNpc)
                    Next

                    If onlyChanged Then
                        If visibleLeaves.Count = 0 Then Continue For
                    ElseIf filterActive AndAlso visibleLeaves.Count = 0 Then
                        ' Un LVLN no tiene head parts / skin / outfit propios, así que NUNCA puede
                        ' satisfacer un término de faceta: con el filtro avanzado sobrevive sólo por un
                        ' hijo que matchee. El texto libre solo conserva el comportamiento viejo (la
                        ' lista misma puede matchear por EditorID / FormID / plugin).
                        If advTerms.Length > 0 Then Continue For
                        If Not NpcDisplayHelpers.MatchesRecordFilter(rec, normalizedFilter) Then Continue For
                    End If
                End If

                visibleLvlns.Add((fid, rec, lvln, visibleLeaves))
            Next

            Dim lvlnsByPlugin = visibleLvlns.
                GroupBy(Function(x) If(x.Record.SourcePluginName, "Unknown")).
                OrderBy(Function(g) LoadOrderSortKey(g.Key)).
                ThenBy(Function(g) g.Key, StringComparer.OrdinalIgnoreCase)

            For Each pluginGroup In lvlnsByPlugin
                Dim grupo As FilaDeArbol = Nothing
                Dim matchCount = 0

                For Each item In pluginGroup.OrderBy(Function(x) x.Data.EditorID, StringComparer.OrdinalIgnoreCase)
                    If grupo Is Nothing Then
                        grupo = modelo.AgregarRaiz(New FilaDeArbol(TipoDeFila.GrupoDeLvlnPorPlugin,
                                                                   $"LVLN_PLUGIN_{pluginGroup.Key}",
                                                                   pluginGroup.Key, 0, Nothing))
                    End If

                    Dim label = If(item.Data.EditorID <> "", item.Data.EditorID, item.FormID.ToString("X8"))
                    Dim filaLvln = grupo.Agregar(New FilaDeArbol(TipoDeFila.Lvln, $"LVLN_{item.FormID:X8}",
                                                                 label, 1, item.Data))

                    Dim childMatchCount = 0
                    If item.VisibleLeaves IsNot Nothing Then
                        For Each leafNpc In item.VisibleLeaves
                            filaLvln.Agregar(New FilaDeArbol(TipoDeFila.NpcDeLvln, $"NPC_{leafNpc.FormID:X8}",
                                                             EtiquetaDeNpc(leafNpc), 2, leafNpc))
                            childMatchCount += 1
                        Next
                    Else
                        Dim leaves As List(Of UInteger) = Nothing
                        If Not _lvlnLeavesCache.TryGetValue(item.FormID, leaves) Then leaves = New List(Of UInteger)
                        For Each leafFid In leaves
                            Dim leafNpc As NPC_Data = Nothing
                            If Not _ctx.NpcCache.TryGetValue(leafFid, leafNpc) Then Continue For
                            filaLvln.Agregar(New FilaDeArbol(TipoDeFila.NpcDeLvln, $"NPC_{leafNpc.FormID:X8}",
                                                             EtiquetaDeNpc(leafNpc), 2, leafNpc))
                            childMatchCount += 1
                        Next
                    End If

                    filaLvln.Expandida = (childMatchCount > 0 AndAlso abrirGrupos) OrElse abiertosAntes.Contains(filaLvln.Clave)
                    matchCount += 1
                Next

                If grupo IsNot Nothing AndAlso grupo.Hijos.Count > 0 Then
                    grupo.Texto = $"{LoadOrderPrefix(pluginGroup.Key, loadOrderWidth)}[LVLN] {pluginGroup.Key} ({matchCount})"
                    grupo.Expandida = abrirGrupos OrElse abiertosAntes.Contains(grupo.Clave)
                End If
            Next
        End If

        TreeViewNPCs.Refrescar()
        swArbol.Stop()
        _msUltimoRepoblado = swArbol.ElapsedMilliseconds

        ' Sólo cuando el repoblado viene de un FILTRO: en la carga inicial el que manda el estado es
        ' LoadDataAsync, con el desglose completo, y pisarlo acá lo borraría.
        If abrirGrupos Then
            SetStatus($"Filter — {modelo.Raices.Count} plugin group(s), {modelo.Visibles.Count} row(s) in {_msUltimoRepoblado} ms")
        End If
    End Sub

    ''' <summary>Las claves de las filas EXPANDIDAS de TODO el árbol, mire o no la expansión de sus
    ''' ancestros. Espejo de <c>ModeloDeArbol.Indexar</c>, que ya lo recorre entero por el mismo motivo:
    ''' el índice describe el ÁRBOL, la expansión sólo decide qué se dibuja.
    ''' <para>Las filas de NPC son hojas (<c>Alternar</c> exige <c>TieneHijos</c>), así que sólo entran
    ''' claves de grupo y de LVLN, que son únicas. El mismo NPC cuelga de su plugin y de cada LVLN como
    ''' objetos DISTINTOS, pero lo que se repite es la clave y el destino es un HashSet: idempotente.
    ''' Tres niveles como máximo y sin ciclos.</para></summary>
    Private Shared Sub RecolectarExpandidas(filas As IEnumerable(Of FilaDeArbol), destino As HashSet(Of String))
        If filas Is Nothing Then Return
        For Each f In filas
            If f Is Nothing Then Continue For
            If f.Expandida AndAlso f.Clave IsNot Nothing Then destino.Add(f.Clave)
            If f.Hijos.Count > 0 Then RecolectarExpandidas(f.Hijos, destino)
        Next
    End Sub

    ''' <summary>La etiqueta de un NPC, del caché; si no está, se arma Y SE GUARDA. Sin guardarla, un NPC
    ''' que no quedó en el caché se re-arma la etiqueta en cada repoblado —o sea en cada tecla— para
    ''' siempre. Un solo sitio: los tres lugares que crean filas de NPC llaman acá en vez de armar la
    ''' etiqueta cada uno por su cuenta.</summary>
    Private Function EtiquetaDeNpc(npc As NPC_Data) As String
        Dim etiqueta As String = Nothing
        If _npcDisplayLabelCache.TryGetValue(npc.FormID, etiqueta) Then Return etiqueta
        etiqueta = NpcDisplayHelpers.BuildNpcDisplayLabel(npc, NombreDeLaFila(npc))
        _npcDisplayLabelCache(npc.FormID) = etiqueta
        Return etiqueta
    End Function


    Private Function BuildTemplateDependencyMap(npcById As IReadOnlyDictionary(Of UInteger, NPC_Data)) As Dictionary(Of UInteger, List(Of TemplateDependencyEdge))
        Dim dependencyMap As New Dictionary(Of UInteger, List(Of TemplateDependencyEdge))

        For Each npc In npcById.Values
            Dim groupedEdges As New Dictionary(Of UInteger, TemplateDependencyEdge)

            For Each dependency In GetTemplateDependencies(npc)
                If Not IsSupportedTemplateSource(dependency.Key, npcById) Then Continue For

                Dim edge As TemplateDependencyEdge = Nothing
                If Not groupedEdges.TryGetValue(dependency.Key, edge) Then
                    edge = New TemplateDependencyEdge With {
                        .SourceFormID = dependency.Key,
                        .DependentNpc = npc
                    }
                    groupedEdges(dependency.Key) = edge
                End If

                If Not edge.Categories.Contains(dependency.Value) Then
                    edge.Categories.Add(dependency.Value)
                End If
            Next

            For Each edge In groupedEdges.Values
                Dim edges As List(Of TemplateDependencyEdge) = Nothing
                If Not dependencyMap.TryGetValue(edge.SourceFormID, edges) Then
                    edges = New List(Of TemplateDependencyEdge)()
                    dependencyMap(edge.SourceFormID) = edges
                End If
                edges.Add(edge)
            Next
        Next

        For Each edges In dependencyMap.Values
            edges.Sort(Function(left, right)
                           Dim compare = StringComparer.OrdinalIgnoreCase.Compare(NpcDisplayHelpers.GetNpcNodeDisplayText(left.DependentNpc, left), NpcDisplayHelpers.GetNpcNodeDisplayText(right.DependentNpc, right))
                           If compare <> 0 Then Return compare
                           Return left.DependentNpc.FormID.CompareTo(right.DependentNpc.FormID)
                       End Function)
        Next

        Return dependencyMap
    End Function

    Private Function BuildTemplateTreeRootSourceIds(npcById As IReadOnlyDictionary(Of UInteger, NPC_Data), dependencyMap As Dictionary(Of UInteger, List(Of TemplateDependencyEdge))) As List(Of UInteger)
        Dim rootIds As New HashSet(Of UInteger)()
        Dim dependentNpcIds As New HashSet(Of UInteger)()

        For Each edges In dependencyMap.Values
            For Each edge In edges
                dependentNpcIds.Add(edge.DependentNpc.FormID)
            Next
        Next

        For Each sourceId In dependencyMap.Keys
            If Not dependentNpcIds.Contains(sourceId) AndAlso IsSupportedTemplateSource(sourceId, npcById) Then
                rootIds.Add(sourceId)
            End If
        Next

        For Each npc In npcById.Values
            If Not GetTemplateDependencies(npc).Any(Function(dep) IsSupportedTemplateSource(dep.Key, npcById)) Then
                rootIds.Add(npc.FormID)
            End If
        Next

        Dim reachableNpcIds = CollectReachableNpcIds(rootIds, dependencyMap, npcById)
        For Each npcId In npcById.Keys
            If Not reachableNpcIds.Contains(npcId) Then
                rootIds.Add(npcId)
            End If
        Next

        Return rootIds.ToList()
    End Function

    Private Function CollectReachableNpcIds(rootSourceIds As IEnumerable(Of UInteger), dependencyMap As Dictionary(Of UInteger, List(Of TemplateDependencyEdge)), npcById As IReadOnlyDictionary(Of UInteger, NPC_Data)) As HashSet(Of UInteger)
        Dim reachableNpcIds As New HashSet(Of UInteger)()
        Dim visitedSources As New HashSet(Of UInteger)()

        For Each sourceId In rootSourceIds
            CollectReachableNpcIds(sourceId, dependencyMap, npcById, reachableNpcIds, visitedSources)
        Next

        Return reachableNpcIds
    End Function

    Private Sub CollectReachableNpcIds(sourceId As UInteger,
                                       dependencyMap As Dictionary(Of UInteger, List(Of TemplateDependencyEdge)),
                                       npcById As IReadOnlyDictionary(Of UInteger, NPC_Data),
                                       reachableNpcIds As HashSet(Of UInteger),
                                       visitedSources As HashSet(Of UInteger))
        If visitedSources.Contains(sourceId) Then Return
        visitedSources.Add(sourceId)

        If npcById.ContainsKey(sourceId) Then
            reachableNpcIds.Add(sourceId)
        End If

        Dim edges As List(Of TemplateDependencyEdge) = Nothing
        If Not dependencyMap.TryGetValue(sourceId, edges) Then Return

        For Each edge In edges
            reachableNpcIds.Add(edge.DependentNpc.FormID)
            CollectReachableNpcIds(edge.DependentNpc.FormID, dependencyMap, npcById, reachableNpcIds, visitedSources)
        Next
    End Sub

    Private Function GetTemplateDependencies(npc As NPC_Data) As List(Of KeyValuePair(Of UInteger, String))
        Dim dependencies As New List(Of KeyValuePair(Of UInteger, String))
        If npc Is Nothing Then Return dependencies

        ' Las banderas se leen UNA vez. Leerlas dentro del bucle son trece resoluciones de ruta por
        ' NPC para el mismo campo, y esto corre por cada NPC del orden de carga.
        Dim flags = npc.Record.ConfigurationTemplateFlags
        For Each category As NPC_TemplateCategory In Canon.CanonInterpretacion.CategoriasDePlantilla
            If Not NpcTemplateHelpers.HasTemplateFlag(flags, category) Then Continue For

            Dim sourceFormID = NpcTemplateHelpers.ResolveTemplateSourceFormID(npc, category)
            If sourceFormID = 0UI Then Continue For

            dependencies.Add(New KeyValuePair(Of UInteger, String)(sourceFormID, NpcManagerFormat.GetTemplateCategoryLabel(category)))
        Next

        Return dependencies
    End Function

    ' ⛔ Acá vivía `BuildTemplateTreeNode`: un árbol de dependencias de template que NADIE llamaba
    ' —su único llamador era ella misma— y que además estaba roto de tres formas a la vez: armaba un
    ' `TreeNode` que nunca usaba, terminaba en un `Return Nothing` incondicional (así que la recursión
    ' siempre recibía Nothing y la lista de hijos quedaba vacía SIEMPRE), y remataba con
    ' `CType(Nothing, TreeNode).Nodes.Add(...)`, que es una NRE segura y sólo era inalcanzable por esa
    ' casualidad. Encima usaba la API de `TreeNode`, que el árbol virtual (`551df68`) reemplazó: revivirla
    ' habría sido reintroducir el control viejo. Borrada el 2026-08-22.


    Private Function IsSupportedTemplateSource(sourceFormID As UInteger, npcById As IReadOnlyDictionary(Of UInteger, NPC_Data)) As Boolean
        If sourceFormID = 0UI Then Return False
        If npcById.ContainsKey(sourceFormID) Then Return True

        Dim sourceRec = _pluginManager.GetRecord(sourceFormID)
        Return sourceRec IsNot Nothing AndAlso sourceRec.Header.Signature = "LVLN"
    End Function

    Private Function MatchesNpcFilter(npc As NPC_Data, dependencyEdge As TemplateDependencyEdge, filter As String) As Boolean
        If String.IsNullOrWhiteSpace(filter) Then Return True
        If npc Is Nothing Then Return False

        ' Fast path: searchable text pre-built en BuildNPCClassification (lowercase concat de los
        ' 5 campos base separados por '|'). Match con un solo IndexOf. dependencyEdge sólo
        ' aplicaba al árbol de dependencias de template, que ya no existe; para la lista plana de NPC
        ' no cambia nada.
        Dim cached As String = Nothing
        If _npcSearchableCache.TryGetValue(npc.FormID, cached) Then
            If cached.Contains(filter, StringComparison.OrdinalIgnoreCase) Then Return True
        Else
            ' Fallback para NPCs no incluidos en el cache (raro — debería estar todo)
            Dim fallback = NpcDisplayHelpers.BuildNpcSearchableText(npc, NombreDeLaFila(npc))
            If fallback.Contains(filter, StringComparison.OrdinalIgnoreCase) Then Return True
        End If
        ' Categorías del template dependency edge no entran al cache (depende del contexto del
        ' template tree, no del NPC). Si hay edge, evaluamos esa sola string adicional.
        If dependencyEdge IsNot Nothing AndAlso dependencyEdge.Categories.Count > 0 Then
            Dim cats = String.Join(" ", dependencyEdge.Categories)
            If cats.Contains(filter, StringComparison.OrdinalIgnoreCase) Then Return True
        End If
        Return False
    End Function


    ' ⛔ `GetTemplateSourceDisplayText` se fue con `BuildTemplateTreeNode`, que era su único llamador.
    ' Lo que sí sigue vivo es `NpcManagerFormat.DescribeRecord`, que es donde vive esa ley.

    ''' <summary>Friend so EditFace_Form / EditBody_Form can read the resolved render state
    ''' (e.g. <see cref="NpcRenderHost.LastFaceTriMorphNames"/>) directly when constructing the
    ''' editor UI from MainForm's last completed render — avoids the order-of-operations issue
    ''' where the editor's own _editorHost isn't populated until its Shown handler runs.</summary>
    Friend _renderHost As NpcRenderHost = Nothing

#If DEBUG Then
    ''' <summary>⛔ SEAM DE ARNÉS, no API de producto. Lo consume Tools\OclusionRenderGate, que necesita el
    ''' pipeline REAL —el mismo contexto, el mismo resolvedor de estado y el mismo colector que usa el
    ''' formulario— para renderizar un NPC completo y medir qué se ocultó. Reimplementar el cableado en el
    ''' gate sería tener DOS pipelines y que el gate midiera el suyo, que es exactamente lo que un gate no
    ''' puede hacer. Sólo lectura: devuelve las referencias ya construidas por el constructor.</summary>
    Friend ReadOnly Property PipelineParaArnes As (Ctx As NpcRenderContext, Estado As NpcStateResolver, Colector As NpcMeshCollector)
        Get
            EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
            Return (_ctx, _stateResolver, _meshCollector)
        End Get
    End Property

    ''' <summary>pre-S7 paso 8: the same HARNESS SEAM for the view's pose resolver (EstadoAbGate --altura [ah-selector]: the height the view
    ''' draws with the session's override and the editor's pending edit). The form's own instance, read-only.</summary>
    Friend ReadOnly Property MorphPoseParaArnes As NpcMorphPoseResolver
        Get
            EsperarLaCargaParaArnes()
            Return _morphPoseResolver
        End Get
    End Property
#End If

    ' Friend (not Private) because OutfitComboEntry.SlotKind is exposed via NpcRenderHost.OutfitEntries.
    Friend Enum OutfitSlotKind
        DefaultOutfit
        SleepOutfit
        NoOutfit
    End Enum

    ''' <summary>One entry of the outfit combo. With the new canonical model, entries enumerate
    ''' <c>(branch, slot_kind)</c> — today one per (DOFT?, SOFT?) of the current base state. A
    ''' sampled realization of ARMO FormIDs is cached per entry; Reroll re-samples via the library.
    ''' Friend (not Private) so <see cref="NpcRenderHost.OutfitEntries"/> can hold the per-host set.</summary>
    Friend Class OutfitComboEntry
        Public Label As String
        Public SlotKind As OutfitSlotKind
        Public OutfitFormID As UInteger
        Public SampledArmorFormIDs As New List(Of UInteger)
        ''' <summary>pre-S7 paso 6 (rev6-13): per ARMO, the chain of LVLI it came out of with its LLKC (keyword, chance) pairs, the outermost
        ''' list winning (OutfitArmorPick.Camino); no entry = the outfit brings it directly. The Object Template selector's context.</summary>
        Public SampledArmorCaminos As New Dictionary(Of UInteger, CaminoDeLvli)
        ''' <summary>pre-S7 paso 6 §3t (user decision of 10-dic, pre_s7\decisiones_usuario.md:148, «Conservar el atuendo»): the entry was built
        ''' from an outfit DRAFT (AddOutfitEntryIfPresent), not drawn from a record's OTFT. A draft entry is never kept by a gesture that is not
        ''' a draw: it is rebuilt from the draft, whose leveled items keep their own cached realization (stable until Reroll), so rebuilding
        ''' it shows an edit of the draft and does not draw again.</summary>
        Public DelBorrador As Boolean
        ''' <summary>pre-S7 paso 6, rev6-48 (revisor implementacion_paso6_r1.md:295): the List level at which this realization was drawn
        ''' (AddOutfitEntryIfPresent) or last found able to come out (AtuendoDelGesto, OutfitResolver.PuedeSalir); 0 for a draft's entry,
        ''' which is never kept. A gesture that keeps the entry at this same level does not ask PuedeSalir again.</summary>
        Public Nivel As Integer
        ''' <summary>pre-S7 paso 6, rev6-52 (revisor implementacion_paso6_r1.md:306-311): the version of the record store
        ''' (<see cref="PluginManager.VersionDeRegistros"/>) read before this realization was drawn (AddOutfitEntryIfPresent) or last found
        ''' able to come out (AtuendoDelGesto); 0 for a draft's entry, which is never kept. A kept entry whose version is not the current one
        ''' asks PuedeSalir again even at the same List level: a record of its path may have changed (the Save read-back mounts what was
        ''' saved in the same PluginManager, MainForm.ApplyPostSaveReadback; RevertAppOverrideInMemory).</summary>
        Public Version As Long

        ''' <summary>A copy for another set of entries (another host, or the same host's new set): the realization's lists are copied too,
        ''' so an editor's host never shares a list with the main view's (the isolation of <see cref="NpcRenderHost.OutfitEntries"/>).</summary>
        Public Function Copia() As OutfitComboEntry
            Return New OutfitComboEntry With {
                .Label = Me.Label,
                .SlotKind = Me.SlotKind,
                .OutfitFormID = Me.OutfitFormID,
                .SampledArmorFormIDs = New List(Of UInteger)(Me.SampledArmorFormIDs),
                .SampledArmorCaminos = New Dictionary(Of UInteger, CaminoDeLvli)(Me.SampledArmorCaminos),
                .DelBorrador = Me.DelBorrador,
                .Nivel = Me.Nivel,
                .Version = Me.Version
            }
        End Function
    End Class

    ''' <summary>pre-S7 paso 6 §3t: the outfit a host has on screen for an NPC - its set of entries and the one selected (the main view's
    ''' combo; an editor's host renders its first entry, <see cref="SelectedOutfitEntryForHost"/>). Read on the UI thread by
    ''' <see cref="AtuendoMostrado"/>; the entries are a copy of the list, not the host's list.</summary>
    Friend NotInheritable Class AtuendoEnPantalla
        Public ReadOnly Entradas As List(Of OutfitComboEntry)
        Public ReadOnly Indice As Integer
        Public Sub New(entradas As List(Of OutfitComboEntry), indice As Integer)
            Me.Entradas = entradas
            Me.Indice = indice
        End Sub
    End Class

    ''' <summary>«Hornear lo que se veia al editar» (RE-Tooling docs\pre_s7_s7\propuesta_edicion_variante.md 2.1): what was seen of a root -
    ''' the anchor of its elections (<see cref="NpcStateResolver.LeveledLeafPin.DelEstado"/>: the leaf of each slot, the List level, the
    ''' legendary, the combination with its context, the worn ARMO's elections), a copy of the resolution's map of lists
    ''' (<see cref="NPCVisualState.HojasPorLista"/>, which the pin does not carry and the leaf policy reads) and a copy of the outfit on screen
    ''' (hl-09: the entries, <see cref="OutfitComboEntry.Copia"/>, and the combo's index; Nothing = none). Immutable: built by ONE function and
    ''' never handed out mutable (<see cref="CopiaDeAtuendo"/>).</summary>
    Friend NotInheritable Class VistaDeRaiz
        Public ReadOnly Pin As NpcStateResolver.LeveledLeafPin
        Public ReadOnly HojasPorLista As IReadOnlyDictionary(Of UInteger, UInteger)
        Private ReadOnly _atuendo As AtuendoEnPantalla

        Private Sub New(pin As NpcStateResolver.LeveledLeafPin, hojasPorLista As IReadOnlyDictionary(Of UInteger, UInteger), atuendo As AtuendoEnPantalla)
            Me.Pin = pin
            Me.HojasPorLista = hojasPorLista
            _atuendo = atuendo
        End Sub

        ''' <summary>A copy of the outfit that was on screen (Nothing = none): a load may keep and change its entries.</summary>
        Public ReadOnly Property Atuendo As AtuendoEnPantalla
            Get
                Return CopiaDeAtuendo(_atuendo)
            End Get
        End Property

        ''' <summary>THE ONE PLACE a view is built from a published state (and the outfit its host showed).</summary>
        Public Shared Function DelEstado(estado As NPCVisualState, atuendo As AtuendoEnPantalla) As VistaDeRaiz
            If estado Is Nothing Then Return Nothing
            Dim mapa As New Dictionary(Of UInteger, UInteger)(estado.HojasPorLista)
#If DEBUG Then
            ' mutant ancla-sin-mapa (EstadoAbGate --g18 R7-2, the bake's reading): the view without the resolution's map
            If NpcGateMutant.Activo("ancla-sin-mapa") Then mapa.Clear()
#End If
            Return New VistaDeRaiz(NpcStateResolver.LeveledLeafPin.DelEstado(estado),
                                   New ObjectModel.ReadOnlyDictionary(Of UInteger, UInteger)(mapa), CopiaDeAtuendo(atuendo))
        End Function

        Private Shared Function CopiaDeAtuendo(a As AtuendoEnPantalla) As AtuendoEnPantalla
            If a Is Nothing Then Return Nothing
            Return New AtuendoEnPantalla(a.Entradas.Select(Function(e) e.Copia()).ToList(), a.Indice)
        End Function
    End Class

    ''' <summary>«Hornear lo que se veia al editar» 2.6.1 (hl-10): the three loads of an NPC and the gesture that reaches each.</summary>
    Friend Enum TipoDeCarga
        ''' <summary><see cref="LoadNPCOnDemandAsync"/>: the click in section 1, choosing it in the tree, the OK of CharGen Options.</summary>
        Seccion1
        ''' <summary><see cref="LoadNPCOnDemandAsync"/> with the NPC's random button (rerollLeveled).</summary>
        Seccion1Azar
        ''' <summary><see cref="LoadNPCOnDemandAsyncFromExisting"/>: repaints, editors, NPC Editor, readback, a choice in the bar.</summary>
        DesdeExistente
        ''' <summary><see cref="LoadLVLNOnDemandAsync"/>: a leveled list of section 2 (its node, its random button, its gender, the level).</summary>
        Seccion2
    End Enum

    Private _currentOutfitEntries As New List(Of OutfitComboEntry)

    ''' <summary>⛔⛔ LA REALIZACION DE RESPALDO, Y ES UNA SOLA. La usa <see cref="PrendasParaRender"/> cuando
    ''' no hay entrada del combo. Sin esto volvia a SORTEAR en cada render: el mismo estado del mismo NPC daba
    ''' 4 prendas y enseguida 7 --MEDIDO con `EstadoAbGate --ropa`--, o sea que el NPC se cambiaba de ropa solo,
    ''' sin que el usuario tocara Reroll. Eso contradice lo que promete <see cref="OutfitComboEntry"/>: la
    ''' realizacion se cachea y solo Reroll vuelve a sortear.
    ''' <para>Clave: el OTFT. VIVE LO QUE VIVE UN JUEGO DE ENTRADAS: se olvida exactamente en los cuatro
    ''' sitios donde se instalan entradas nuevas, que es cuando el sorteo puede cambiar con razon. Por eso no
    ''' hace falta un caso aparte para Reroll: re-sortear reconstruye e instala entradas.</para>
    ''' <para>§3t (decision del usuario del 10-dic, pre_s7\decisiones_usuario.md:148): un gesto que no es de azar que CONSERVA el
    ''' atuendo no instala entradas nuevas, asi que no la olvida (<see cref="AtuendoDelGesto"/>, Reconstruidas).</para>
    ''' <para>Con SyncLock porque los renders corren en `Task.Run` y dos pueden entrar juntos; sin el, cada
    ''' uno sortearia el suyo y volveriamos al defecto por otro camino.</para></summary>
    Private ReadOnly _respaldoDeRealizacion As New Dictionary(Of UInteger, OutfitComboEntry)

    ''' <summary>Se llama donde se instalan entradas nuevas: ahi muere la realizacion de respaldo.</summary>
    Private Sub OlvidarRespaldoDeRealizacion()
        SyncLock _respaldoDeRealizacion
            _respaldoDeRealizacion.Clear()
        End SyncLock
    End Sub
    Private _suppressOutfitComboEvent As Boolean = False

    ''' <summary>Estilo de una fila: la MISMA ley de colores y fuentes de siempre —gris si el NPC sólo
    ''' sirve de plantilla, azul si es una leveled list, negrita si tiene cambios sin guardar, tachado y
    ''' rojo si está marcado para borrar, y el resaltado suave de la multi-selección—.
    '''
    ''' <para>Los colores salen de <see cref="ColoresDelArbol"/>, o sea de <c>SystemColors</c>: un color
    ''' escrito a mano pierde el contraste apenas el usuario cambia a tema oscuro o a alto contraste.</para>
    '''
    ''' <para>El FONDO de la selección del sistema lo pinta el control (con el par
    ''' Highlight/HighlightText); acá sólo se pide el resaltado PROPIO de la multi-selección, que es un
    ''' concepto distinto —los NPC elegidos para actuar en lote— y por eso tiene su tono.</para></summary>
    Private Sub TreeViewNPCs_PintarFila(sender As Object, e As PintarFilaEventArgs) Handles TreeViewNPCs.PintarFila
        UniversoDeLaCarga.Tocado("MainForm.TreeViewNPCs_PintarFila")
        Dim npc = e.Fila.Npc
        Dim esLvln = (e.Fila.Tipo = TipoDeFila.Lvln)

        e.Estilo.Texto = ColoresDelArbol.Texto
        If npc IsNot Nothing AndAlso IsTemplateOnly(npc) Then
            e.Estilo.Texto = ColoresDelArbol.Apagado
        ElseIf esLvln Then
            e.Estilo.Texto = ColoresDelArbol.Acento
        End If

        ' Con cambios sin guardar va en negrita. La fuente se deriva una vez de la del control.
        Dim fuente = TreeViewNPCs.Font
        If npc IsNot Nothing AndAlso _dirtyNpcs.Contains(npc.FormID) Then
            If _dirtyNodeFont Is Nothing Then _dirtyNodeFont = New Font(TreeViewNPCs.Font, FontStyle.Bold)
            fuente = _dirtyNodeFont
        End If

        ' Marcado para borrar: tachado y rojo, y le gana a la negrita — un record que está por
        ' desaparecer del plugin no puede leerse además como "edición pendiente".
        If npc IsNot Nothing AndAlso _recordsToRemove.Contains(npc.FormID) Then
            If _deleteNodeFont Is Nothing Then _deleteNodeFont = New Font(TreeViewNPCs.Font, FontStyle.Strikeout)
            fuente = _deleteNodeFont
            e.Estilo.Texto = ColoresDelArbol.Peligro
        End If
        e.Estilo.Fuente = fuente

        ' ⛔ EL RESALTADO FUERTE ES DEL QUE SE ESTÁ VIENDO EN EL VISOR, no del enfocado. Con una
        ' multi-selección el visor muestra un sorteado (`_currentRandomPickFormID`) que NO es la fila
        ' enfocada; con selección simple los dos son el mismo. Es la ley que declara la doc de ese campo
        ' —"painted with the full highlight; the rest of the set gets a paler one so the user can see
        ' which member was rolled"— y que hasta ahora no se cumplía.
        ' Se pide el PAR del sistema, no un color: los colores del sistema vienen de a dos y el control
        ' los aplica juntos. Ver `EstiloDeFila.ResaltadoDelSistema`.
        ' Como el resaltado va por FormID, las DOS copias del mismo NPC —la de su plugin y la de cada
        ' LVLN que lo lista— se marcan juntas, que es la misma semántica que ya tiene `_selectedNpcFormIDs`
        ' ("an NPC that appears under several nodes highlights everywhere at once").
        If npc IsNot Nothing AndAlso _currentRandomPickFormID <> 0UI Then
            e.Estilo.ResaltadoDelSistema = (npc.FormID = _currentRandomPickFormID)
        End If
        ' Y el resto del lote, el tono suave.
        ' ⛔ ANTES ESTA RAMA ERA INALCANZABLE. La condición era
        '   `enElConjunto AndAlso Not esElRenderizado AndAlso Not e.SeleccionadaPorElSistema`,
        ' y `SeleccionadaPorElSistema` traía el LOTE y no el foco —el mismo conjunto del que sale
        ' `_selectedNpcFormIDs`, MainForm.vb:5036-5039—, así que el primer término implicaba el tercero y
        ' el `And` daba False SIEMPRE. `SeleccionSuave` no se pintó nunca y los N NPC de un lote salían
        ' los N en azul pleno, sin forma de ver cuál estaba en el visor.
        If e.EnElLote AndAlso Not e.Estilo.ResaltadoDelSistema Then
            e.Estilo.Fondo = ColoresDelArbol.SeleccionSuave
        End If
    End Sub

    ''' <summary>El foco del árbol se movió: refresca el panel de detalles. NO toca el conjunto
    ''' seleccionado — de eso se ocupa <see cref="TreeViewNPCs_SeleccionCambiada"/>, y separarlos es lo que
    ''' evita que se peleen (el orden entre "cambió el foco" y "cambió la selección" no está garantizado).</summary>
    Private Sub TreeViewNPCs_FilaEnfocada(sender As Object, e As FilaEventArgs) Handles TreeViewNPCs.FilaEnfocada
        UniversoDeLaCarga.Tocado("MainForm.TreeViewNPCs_FilaEnfocada")
        Dim npc = e.Fila?.Npc
        PopulateRecordDetails(npc)
        ' Se anota qué NPC muestra el panel para que el render con retardo (RenderFromCurrentSelection,
        ' ~180 ms después) pueda saltearse rearmar el mismo árbol de detalles en el caso común de
        ' selección simple — hoy se construye dos veces. Ver _detailsAfterSelectFormID.
        _detailsAfterSelectFormID = If(npc IsNot Nothing, npc.FormID, 0UI)
        ' El gate de Export FOMOD es por PLUGIN (nodo raíz o NPC): respuesta inmediata acá, y otra vez en
        ' el render con retardo (idempotente y barato).
        UpdateExportFomodEnabled()
    End Sub

    ''' <summary>Cambió el CONJUNTO seleccionado del árbol: se traduce a los FormID de NPC con los que
    ''' trabaja el resto de la app.
    '''
    ''' <para>⛔ LA MECÁNICA DE SELECCIÓN VIVE EN EL CONTROL, NO ACÁ: no reintroducir un ancla propia, un
    ''' rango con Shift o un alternado con Ctrl acá (duplicaría lo que el control de lista ya sabe hacer,
    ''' con la semántica escrita en dos lugares). Acá sólo se DERIVA: las filas que no son NPC —cabeceras
    ''' de plugin, leveled lists— no aportan FormID, así que seleccionar una vacía el conjunto.</para></summary>
    Private Sub TreeViewNPCs_SeleccionCambiada(sender As Object, e As EventArgs) Handles TreeViewNPCs.SeleccionCambiada
        _selectedNpcFormIDs.Clear()
        For Each fila In TreeViewNPCs.Seleccionadas
            Dim npc = fila.Npc
            If npc IsNot Nothing Then _selectedNpcFormIDs.Add(npc.FormID)
        Next
        TreeViewNPCs.Invalidate()
        RestartSelectionDebounce()
        ' pre-S7 paso 6e: with 2 or more NPC the bar's dropdowns are disabled (propuesta §2.10.4 «Multiselección»)
        RearmarVariant()
    End Sub

    ''' <summary>Click en una fila. El botón derecho abre el menú contextual, y SÓLO sobre NPC —nunca
    ''' sobre una cabecera de plugin, un LVLN o el vacío—. Los objetivos son toda la multi-selección si el
    ''' click cayó adentro, o ese NPC solo si cayó afuera. No arranca ningún render: un click de menú no
    ''' puede costar trabajo pesado.</summary>
    Private Sub TreeViewNPCs_FilaClickeada(sender As Object, e As FilaEventArgs) Handles TreeViewNPCs.FilaClickeada
        If e.Boton <> MouseButtons.Right Then Return
        Dim npc = e.Fila?.Npc
        If npc Is Nothing Then Return

        _contextMenuTargets.Clear()
        If _selectedNpcFormIDs.Count > 1 AndAlso _selectedNpcFormIDs.Contains(npc.FormID) Then
            _contextMenuTargets.AddRange(_selectedNpcFormIDs)
        Else
            ' El control ya dejó seleccionada la fila clickeada (ver OnMouseDown), así que acá sólo se
            ' fija cuál es el que se va a renderizar y se arma el objetivo.
            _currentRandomPickFormID = npc.FormID
            _contextMenuTargets.Add(npc.FormID)
            TreeViewNPCs.Invalidate()
        End If
        _contextMenuNpcFormID = npc.FormID

        ' Reset sólo tiene sentido si algún objetivo tiene algo que descartar.
        MenuItemResetOverlay.Enabled = _contextMenuTargets.Any(
            Function(fid) _appliedPresets.ContainsKey(fid) OrElse _dirtyNpcs.Contains(fid))

        ' El texto de marcar-para-borrar pasa a "Unmark delete" sólo cuando TODOS los objetivos ya están
        ' marcados, así una selección mixta re-marca los que faltan (idempotente) en vez de desmarcar todo.
        Dim allMarked = _contextMenuTargets.Count > 0 AndAlso _contextMenuTargets.All(AddressOf _recordsToRemove.Contains)
        MenuItemMarkToDelete.Text = If(allMarked, "Unmark delete", "Mark to delete (on Save)")

        TreeViewNpcsContextMenu.Show(TreeViewNPCs, e.Punto)
    End Sub

    ''' <summary>Right-click "Mark to delete (on Save)" — toggle every context target in
    ''' <see cref="_recordsToRemove"/>. On the next Save the writer's Phase 2a drops these records from the
    ''' plugin (a saved NEW record vanishes, an OVERRIDE reverts to the base) — and if the FormID is NOT in
    ''' the target ESP it is simply never written, so this is a safe no-op for base records with no override.
    ''' Marked nodes render struck-through (see <see cref="TreeViewNPCs_PintarFila"/>). The label flipped to
    ''' "Unmark delete" when all targets were already marked, so this un-marks in that case.</summary>
    Private Sub MenuItemMarkToDelete_Click(sender As Object, e As EventArgs) Handles MenuItemMarkToDelete.Click
        If _contextMenuTargets.Count = 0 Then Return
        Dim allMarked = _contextMenuTargets.All(AddressOf _recordsToRemove.Contains)
        For Each fid In _contextMenuTargets
            If allMarked Then
                _recordsToRemove.Remove(fid)
            Else
                _recordsToRemove.Add(fid)
            End If
        Next
        TreeViewNPCs.Invalidate()
        ' A pending deletion is savable work → enable Save even when no NPC is selected.
        If _recordsToRemove.Count > 0 Then ButtonSavePlugin.Enabled = True
    End Sub






    ''' <summary>(Re)start the selection debounce so the render fires once the selection settles.
    ''' Also refreshes the Re-roll enable state + the selection-count readout immediately (not only
    ''' after the debounced render) so the user gets instant feedback on the true set size.</summary>
    Private Sub RestartSelectionDebounce()
        RefreshMultiSelectControls()
        _selectionDebounceTimer.Stop()
        _selectionDebounceTimer.Start()
    End Sub

    Private Sub SelectionDebounceTimer_Tick(sender As Object, e As EventArgs) Handles _selectionDebounceTimer.Tick
        UniversoDeLaCarga.Tocado("MainForm.SelectionDebounceTimer_Tick")
        _selectionDebounceTimer.Stop()
        RenderFromCurrentSelection()
    End Sub

    ''' <summary>Render the current selection: a single NPC renders directly; a multi-selection
    ''' renders ONE random member (ad-hoc leveled list); an LVLN node renders its own random roll;
    ''' anything else clears the per-NPC action controls.</summary>
    Private Sub RenderFromCurrentSelection()
        ' Per-plugin Export FOMOD gate — covers every debounced path, including the plugin-root
        ' branch below that ends in DisableNpcActionControls (which deliberately skips this button).
        UpdateExportFomodEnabled()
        ' Clear the viewport before the (possibly async) load so the previous NPC doesn't linger.
        ClearPreviewImmediate()
        If _selectedNpcFormIDs.Count >= 1 Then
            Dim targetFid = PickRenderTargetFromSelection()
            Dim npc As NPC_Data = Nothing
            If targetFid <> 0UI AndAlso _ctx.NpcCache.TryGetValue(targetFid, npc) AndAlso npc IsNot Nothing Then
                _currentRandomPickFormID = targetFid
                RefreshMultiSelectControls()
                TreeViewNPCs.Invalidate()
                ' AfterSelect already built the detail tree synchronously for the focused node, so
                ' skip the identical rebuild here when this render targets that same NPC (single
                ' select). Consume the flag so a later re-render of the same NPC still refreshes
                ' (overlay preview, CharGen options re-render, reload).
                Dim detailsAlreadyShown = (_detailsAfterSelectFormID = targetFid)
                _detailsAfterSelectFormID = 0UI
                If Not detailsAlreadyShown Then PopulateRecordDetails(npc)
                Dim reqVersion = Interlocked.Increment(_previewRequestVersion)
                LoadNPCOnDemandAsync(npc, reqVersion)
                Return
            End If
        End If

        _currentRandomPickFormID = 0UI
        RefreshMultiSelectControls()
        TreeViewNPCs.Invalidate()
        Dim lvln = TryCast(TreeViewNPCs.FilaEnfocadaActual()?.Tag, Canon.ILvln)
        If lvln IsNot Nothing Then
            Dim requestVersion = Interlocked.Increment(_previewRequestVersion)
            LoadLVLNOnDemandAsync(lvln, requestVersion)
        Else
            DisableNpcActionControls()
        End If
    End Sub

    ''' <summary>Pick the FormID to render from the current selection (treated as an ad-hoc leveled
    ''' list): the only member when one is selected, else a random member honoring the gender combo
    ''' filter (the same filter as the leaf of a leveled list, NpcStateResolver.HojaFiltradaPorGenero). <paramref name="avoid"/>, when non-zero, is
    ''' not re-picked as long as another candidate exists (used by the NPC Re-roll to show a
    ''' different one).</summary>
    Private Function PickRenderTargetFromSelection(Optional avoid As UInteger = 0UI) As UInteger
        If _selectedNpcFormIDs.Count = 0 Then Return 0UI

        Dim candidates = _selectedNpcFormIDs.ToList()

        ' Gender filter (Random = no filter). Falls back to the unfiltered set if the filter would
        ' leave nothing (e.g. an all-male selection with the Female filter).
        Dim genderFilter = CurrentGenderFilter
        If genderFilter <> GenderFilterMode.Random Then
            Dim filtered = candidates.Where(
                Function(fid)
                    Dim n As NPC_Data = Nothing
                    If _ctx.NpcCache.TryGetValue(fid, n) AndAlso n IsNot Nothing Then
                        Return If(genderFilter = GenderFilterMode.Female, n.Record.ConfigurationFlagsFemale, Not n.Record.ConfigurationFlagsFemale)
                    End If
                    Return True
                End Function).ToList()
            If filtered.Count > 0 Then candidates = filtered
        End If

        ' Prefer not to re-pick the one already shown when there's an alternative.
        If avoid <> 0UI AndAlso candidates.Count > 1 Then
            candidates = candidates.Where(Function(fid) fid <> avoid).ToList()
        End If

        If candidates.Count = 1 Then Return candidates(0)
        ' §3q (rev6-27): the multi-selection is the app's own gesture (no engine counterpart: an ad-hoc list of the user's NPCs, not a
        ' leveled list); its pick draws from THE session's generator (NpcStateResolver.Generador, Ent(n)), the one source of every draw of
        ' the app, so a harness's SetSeed reproduces it too (before: a second generator, System.Random)
        Return candidates(NpcStateResolver.SortearDeLaSesion(candidates.Count))
    End Function

    ''' <summary>NPC Re-roll over the multi-selection: render a different (gender-filtered) random
    ''' member without changing the selection. Driven by the existing <see cref="ButtonRandomNPC"/>
    ''' and the gender combo when 2+ NPCs are selected.</summary>
    Private Sub RerollFromSelection()
        If _selectedNpcFormIDs.Count < 2 Then Return
        Dim pick = PickRenderTargetFromSelection(avoid:=_currentRandomPickFormID)
        Dim npc As NPC_Data = Nothing
        If pick = 0UI OrElse Not _ctx.NpcCache.TryGetValue(pick, npc) OrElse npc Is Nothing Then Return
        _currentRandomPickFormID = pick
        TreeViewNPCs.Invalidate()
        PopulateRecordDetails(npc)
        Dim reqVersion = Interlocked.Increment(_previewRequestVersion)
        ' Gesto de azar: re-sortea tambien la LVLN de su cadena. Ver el param `rerollLeveled`.
        LoadNPCOnDemandAsync(npc, reqVersion, rerollLeveled:=True)
    End Sub

    ''' <summary>Refresh controls that depend on the multi-selection: when 2+ NPCs are selected the
    ''' selection behaves as an ad-hoc leveled list, so enable the existing NPC Re-roll button
    ''' (<see cref="ButtonRandomNPC"/>) and the gender filter, and show the true selection count in
    ''' the title. The single/none state is set authoritatively by the render
    ''' (LoadNPCOnDemandAsync / LoadLVLNOnDemandAsync), so this only force-enables for the multi case.</summary>
    Private Sub RefreshMultiSelectControls()
        If _selectedNpcFormIDs.Count >= 2 Then
            If ButtonRandomNPC IsNot Nothing Then ButtonRandomNPC.Enabled = True
            If ComboBoxGender IsNot Nothing Then ComboBoxGender.Enabled = True
        End If
        Dim n = _selectedNpcFormIDs.Count
        Me.Text = If(n = 0, TituloBase, $"{TituloBase}  —  {n} NPC(s) selected")
    End Sub

    ''' <summary>Context-menu "Mark as changed": flags the NPC dirty (bold) even with no overlay, so
    ''' a subsequent Save emits a forwarded (identity) override for it.</summary>
    Private Sub MenuItemMarkChanged_Click(sender As Object, e As EventArgs) Handles MenuItemMarkChanged.Click
        Dim targets = If(_contextMenuTargets.Count > 0, _contextMenuTargets, New List(Of UInteger) From {_contextMenuNpcFormID})
        Dim changed As Boolean = False
        For Each fid In targets
            If MarcarPendiente(fid, _renderHost) Then changed = True
        Next
        If changed Then RefreshTreeAfterDirtyChange()
    End Sub

    ''' <summary>Context-menu "Save Selected": opens the Save ESP/ESM dialog defaulting to the
    ''' "Selected" scope (the NPC multi-selection). The toolbar Save button defaults to "All changed".</summary>
    Private Async Sub MenuItemSaveSelected_Click(sender As Object, e As EventArgs) Handles MenuItemSaveSelected.Click
        UniversoDeLaCarga.Tocado("MainForm.MenuItemSaveSelected_Click")
        Await LaunchSaveDialogAsync(defaultToSelected:=True)
    End Sub

    ''' <summary>Context-menu "Build CharGen (loose) — Selected": bake CharGen loose for every selected
    ''' NPC. One NPC → blocking msgbox (same as the toolbar single path); many → a determinate progress
    ''' dialog (see <see cref="BuildCharGenForSelectionAsync"/>).</summary>
    Private Async Sub MenuItemBuildChargen_Click(sender As Object, e As EventArgs) Handles MenuItemBuildChargen.Click
        UniversoDeLaCarga.Tocado("MainForm.MenuItemBuildChargen_Click")
        ' Game-aware bake (no blocking gate).
        Dim targets = If(_contextMenuTargets.Count > 0, _contextMenuTargets.Distinct().ToList(), New List(Of UInteger))
        If targets.Count = 0 Then Return
        If targets.Count = 1 Then
            Await BuildCharGenSingle(targets(0))
        Else
            Await BuildCharGenForSelectionAsync(targets)
        End If
    End Sub

    ''' <summary>Context-menu "Reset": discard the in-memory overlay for the NPC. The NPC reverts to its
    ''' current baseline record: the saved override if it was saved this session (MergeOverridePlugin put
    ''' it in GetRecord), else vanilla. Does NOT touch disk itself — but an NPC with F4SE data persisted
    ''' on disk (sidecar row → BodyGen .ini → VMAD apply-script) STAYS dirty so the next Save prunes that
    ''' state and the game ends up matching the pristine preview (WYSIWYG routing): leaving it clean here
    ''' would make "Reset → Save" a silent no-op, with the game / next session still showing the discarded
    ''' edits. NPCs never saved just drop their dirty flag.
    ''' Destructive (drops BodyMorphs/Skin edits too) → confirmation first.</summary>
    Private Async Sub MenuItemResetOverlay_Click(sender As Object, e As EventArgs) Handles MenuItemResetOverlay.Click
        UniversoDeLaCarga.Tocado("MainForm.MenuItemResetOverlay_Click")
        Dim sourceTargets = If(_contextMenuTargets.Count > 0, _contextMenuTargets, New List(Of UInteger) From {_contextMenuNpcFormID})
        ' Only NPCs that actually have something to discard (LM overlay, NPC-record override, or dirty mark).
        Dim targets = sourceTargets.
            Where(Function(fid) fid <> 0UI AndAlso (_appliedPresets.ContainsKey(fid) OrElse _npcRecordOverrides.ContainsKey(fid) OrElse _dirtyNpcs.Contains(fid))).
            Distinct().ToList()
        If targets.Count = 0 Then Return

        Dim prompt = If(targets.Count = 1,
            "Discard all in-memory changes for this NPC (including BodyMorphs / Skin / Overlays edits) and revert to its current record?",
            $"Discard all in-memory changes for the {targets.Count} selected NPCs (including BodyMorphs / Skin / Overlays edits) and revert each to its current record?")
        If MessageBox.Show(Me,
                           prompt & vbCrLf & vbCrLf &
                           "Nothing on disk changes now. NPCs whose body edits were already saved stay marked " &
                           "as changed: the next Save removes them from the .bssliders sidecar, re-emits the " &
                           "BodyGen .ini and writes a cleanup helper script, so the game matches this preview.",
                           "Reset NPC", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) <> DialogResult.Yes Then
            Return
        End If
        Await DescartarCambiosEnMemoriaAsync(targets)
    End Sub

    ''' <summary>El cuerpo de Reset tras la confirmacion (extraido en la RONDA 12 para que un arnes corra EL MISMO camino
    ''' sin el MessageBox). <paramref name="targets"/> = los NPC con algo que descartar.</summary>
    Friend Async Function DescartarCambiosEnMemoriaAsync(targets As List(Of UInteger)) As Task
        Dim shownFormID As UInteger = If(_renderHost IsNot Nothing AndAlso _renderHost.LastRenderedState IsNot Nothing,
                                         _renderHost.LastRenderedState.RootNpcFormID, 0UI)
        Dim mustReRender As Boolean = False
        For Each fid In targets
            _appliedPresets.Remove(fid)
            ' NPC-record edits (name/flags/race/keywords/factions/… from NpcEditor_Form) are an authored overlay
            ' too — clear them here so "revert to record" actually reverts them like every other overlay does.
            _npcRecordOverrides.Remove(fid)
            ' NpcEditor_Form applies its edit by mutating the LIVE parse-cache instance for immediate preview, so
            ' clearing the override bag alone would NOT undo the visible edit. Drop the mutated instance from the
            ' cache; the session refresh below re-parses the base record fresh (GetParsedNpc) into the cache AND the list.
            Dim discardedNpc As NPC_Data = Nothing
            _ctx.NpcCache.TryRemove(fid, discardedNpc)
            ' WYSIWYG routing: when this NPC has F4SE data already persisted
            ' (sidecar row → BodyGen .ini → VMAD apply-script), the revert only reaches the game after a
            ' Save prunes it — so KEEP the NPC dirty and let the normal "Save (all changed)" route there:
            ' MergeOneNpcIntoSidecar rebuilds an EMPTY row (Write() drops it), the BodyGen .ini is
            ' re-emitted without the NPC, and NpcApplyScriptEmitter.ApplyToNpc emits the CLEANUP
            ' apply-script that undoes the co-save state in-game. Without this the post-reset preview
            ' showed a state that existed nowhere: not on disk, not in-game, and not on the next app
            ' launch (sidecar hydration resurrected the edits).
            ' «Hornear lo que se veia al editar» hl-07: the sidecar-backed NPC stays pending, without the anchor of the reverted edit
            If _sidecarBackedNpcs.Contains(fid) Then
                MarcarPendiente(fid, Nothing)
                QuitarAncla(fid)
            Else
                QuitarMarcaDePendiente(fid)
            End If
            If fid = shownFormID Then mustReRender = True
        Next
        ' ⛔⛔ RONDA 12 (rev-32): sacar la instancia de la cache NO alcanzaba. `_allNPCs` seguia con la instancia MUTADA
        ' (la lista y la cache comparten instancias) y el siguiente commit del NPC Editor la re-sembraba en la cache: la
        ' edicion descartada volvia (preview, herederos, sexo efectivo del guardado). Y los nombres HEREDADOS quedaban con
        ' el FULL descartado. La sede del refresco de la sesion reemplaza en `_allNPCs` la instancia de cada NPC reseteado
        ' por el parse limpio que `GetParsedNpc` deja en la cache, rehace los nombres heredados de todos y los caches
        ' derivados de los afectados. Es la MISMA sede que corre tras el NPC Editor.
        If RefrescarSesionTrasCambioDeRecords(Nothing) Then OrdenarNpcs()
        ' El record de los reseteados volvio al del archivo: raza, head parts, atuendo... lo que el filtro avanzado cachea.
        _filterIndex?.InvalidateNpcState()
        ' Y se REPUEBLA: las filas copian el texto al construirse y apuntan a la instancia vieja (`FilaDeArbol.Npc`); un
        ' `Invalidate` redibujaba el nombre descartado. Cubre tambien lo de `RefreshTreeAfterDirtyChange` ("solo cambiados").
        PopulateNPCTree(_pendingTreeFilter)

        ' Re-render from the baseline only if the currently-shown NPC was among those reset. GetParsedNpc re-parses
        ' on the miss we just created above, so the preview shows the pristine record, not the mutated cache instance.
        If mustReRender AndAlso shownFormID <> 0UI Then
            Dim npc As NPC_Data = _ctx.GetParsedNpc(shownFormID)
            If npc IsNot Nothing Then
                Try
                    Dim version = Interlocked.Increment(_previewRequestVersion)
                    Await LoadNPCOnDemandAsyncFromExisting(npc, version)
                Catch ex As Exception
                    MessageBox.Show($"Failed to re-render after reset: {ex.Message}", "Reset NPC",
                                    MessageBoxButtons.OK, MessageBoxIcon.Error)
                End Try
            End If
        End If
    End Function

    ''' <summary>Limpia el viewport inmediatamente al cambiar de selección.
    ''' El pipeline en Render.vb trata Shapes vacío como reset: Clean(False) + CleanTextures()
    ''' + LoadedShapes.Clear() — sin mensaje al usuario. Si la carga async del nuevo NPC produce
    ''' 0 shapes (caso robot con OBTE pool vacío), el preview queda vacío en lugar de mostrar
    ''' el render del NPC anterior.</summary>
    Private Sub ClearPreviewImmediate()
        If _renderHost Is Nothing OrElse _renderHost.PreviewCtl Is Nothing Then Return
        _renderHost.PreviewCtl.RenderShapes(Array.Empty(Of IRenderableShape)())
    End Sub

    ''' <summary>Restaura el estado "sin NPC seleccionado" de los controles de acción por-NPC
    ''' (el mismo baseline que fija el Designer al arrancar, en MainForm.Designer.vb
    ''' InitializeComponent). ⛔ El único llamador es <see cref="RenderFromCurrentSelection"/>, NO el
    ''' handler del foco: el doc decía otra cosa y eso hacía creer que suprimir un aviso de foco apagaba
    ''' estos botones. Corre cuando la selección del árbol cae en un nodo NO accionable: un root de plugin / grupo "[LVLN]" (Tag = Nothing) o
    ''' ausencia de nodo. Sin esto los botones quedaban habilitados apuntando vía
    ''' <c>_renderHost.LastRenderedState</c> / <c>CurrentBaseState</c> al NPC cargado previamente
    ''' (ButtonEditBody/EditFace/CopyLook/SavePlugin/… leen ese estado), de modo que la acción
    ''' operaba sobre la selección vieja. Los handlers de NPC (LoadNPCOnDemandAsync) y de LVLN
    ''' (LoadLVLNOnDemandAsync) re-habilitan lo que corresponde al cargar una selección válida.
    ''' Corre siempre en el UI thread (AfterSelect es un event handler de WinForms).</summary>
    Private Sub DisableNpcActionControls()
        ButtonEditFace.Enabled = False
        ButtonEditBody.Enabled = False
        ButtonEditOutfit.Enabled = False
        ButtonEditNpc.Enabled = False
        ButtonEditHeadParts.Enabled = False
        ButtonLoadLooksmenu.Enabled = False
        ButtonSaveLooksmenu.Enabled = False
        ButtonCopyLook.Enabled = False
        ButtonPasteLook.Enabled = False
        ' Save stays available when there is pending work to write even with no NPC selected — dirty NPCs
        ' OR records marked for deletion (a mark-to-delete alone must still let the user Save to drop them).
        ButtonSavePlugin.Enabled = (_dirtyNpcs.Count > 0 OrElse _recordsToRemove.Count > 0)
        ButtonBuildCharGen.Enabled = False
        ButtonSaveSceneNif.Enabled = False
        ' ButtonExportFomod deliberately NOT touched here: its gating is per-PLUGIN, not per-NPC —
        ' a plugin-root selection (Tag=Nothing) lands in this method and must KEEP the button
        ' enabled. UpdateExportFomodEnabled() runs in the same selection flows and fixes it up.
    End Sub

    ''' <summary>Plugin (file name with extension) the current tree selection points at, for the
    ''' Export FOMOD gate: an NPC leaf resolves to its winning plugin, a top-level plugin-root
    ''' node ("PLUGIN_&lt;name&gt;", Tag=Nothing) resolves to its own name. Anything else (LVLN
    ''' roots, group nodes, no selection) → Nothing.</summary>
    Private Function SelectedPluginForFomodExport() As String
        Dim fila = TreeViewNPCs.FilaEnfocadaActual()
        If fila Is Nothing Then Return Nothing
        Dim npc = fila.Npc
        If npc IsNot Nothing Then Return npc.PluginName
        ' Cabecera de plugin de la sección 1: el nombre sale de la CLAVE, nunca del texto —el texto
        ' lleva el prefijo "[00042] " y la cuenta "(23)".
        If fila.Tipo = TipoDeFila.GrupoDePlugin Then
            Return fila.Clave.Substring("PLUGIN_".Length)
        End If
        Return Nothing
    End Function

    ''' <summary>Export FOMOD gate: enabled ONLY when the selection resolves to a plugin AUTHORED
    ''' by this app (TES4.CNAM marker, <see cref="PluginManager.IsNpcManagerPlugin"/>) whose file
    ''' exists on disk. Cheap (dict lookup + File.Exists) — safe to call on every selection
    ''' change. Called from AfterSelect + RenderFromCurrentSelection + after a Save ESP.</summary>
    Private Sub UpdateExportFomodEnabled()
        Dim pluginName = SelectedPluginForFomodExport()
        ButtonExportFomod.Enabled =
            Not String.IsNullOrEmpty(pluginName) AndAlso
            _pluginManager IsNot Nothing AndAlso
            _pluginManager.IsNpcManagerPlugin(pluginName) AndAlso
            IO.File.Exists(IO.Path.Combine(_dataPath, pluginName))
    End Sub

    ''' <summary>Open the Export FOMOD dialog for the selected app-authored plugin. The dialog
    ''' owns metadata editing (persisted to &lt;plugin&gt;.fomodmeta.json), manifest validation and
    ''' the ZIP write; this handler only resolves the plugin, its NPC FormIDs (needed for the
    ''' loose-only FaceGen enumeration) and whether the plugin has unsaved changes (surfaced as a
    ''' "Save ESP first" warning inside the dialog — the ZIP always reflects DISK state).</summary>
    Private Sub ButtonExportFomod_Click(sender As Object, e As EventArgs) Handles ButtonExportFomod.Click
        Dim pluginName = SelectedPluginForFomodExport()
        If String.IsNullOrEmpty(pluginName) OrElse Not _pluginManager.IsNpcManagerPlugin(pluginName) Then Return
        Dim espFullPath = IO.Path.Combine(_dataPath, pluginName)
        If Not IO.File.Exists(espFullPath) Then
            MessageBox.Show(Me, $"Plugin file not found on disk: {espFullPath}", "Export FOMOD",
                            MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return
        End If

        ' Global FormIDs of the NPC_ records whose winning version lives in this plugin (same
        ' criterion as GetAuthoredRecords) — the exporter needs them to enumerate per-NPC FaceGen
        ' loose files when the app is configured loose-only.
        Dim npcFormIDs As New List(Of UInteger)
        Dim recs = _pluginManager.GetRecordsOfType("NPC_")
        If recs IsNot Nothing Then
            For Each rec In recs
                If rec IsNot Nothing AndAlso String.Equals(rec.SourcePluginName, pluginName, StringComparison.OrdinalIgnoreCase) Then
                    npcFormIDs.Add(rec.Header.FormID)
                End If
            Next
        End If

        ' Unsaved-work check SCOPED to this plugin: a dirty NPC (or a mark-to-delete) whose winning
        ' record lives here means the on-disk plugin lags the editor → the dialog shows the
        ' "Save ESP first" warning.
        Dim hasUnsaved As Boolean = False
        For Each fid In _dirtyNpcs.Concat(_recordsToRemove)
            Dim rec = _pluginManager.GetRecord(fid)
            If rec IsNot Nothing AndAlso String.Equals(rec.SourcePluginName, pluginName, StringComparison.OrdinalIgnoreCase) Then
                hasUnsaved = True
                Exit For
            End If
        Next

        ' Preview capture for the optional wizard screenshot: whatever the main viewport shows. Best-effort - Nothing (no GL frame /
        ' capture failure) just disables the "Include screenshot" checkbox in the dialog. F9 (r3 rev-15): REQUESTED, not waited for - it
        ' arrives from the next complete frame while the dialog is open (the checkbox stays disabled until then: SetPreviewImage).
        Dim previewShot As Bitmap = Nothing
        Dim dialogOpen = True
        Try
            Using dlg As New FomodExport_Form(espFullPath, pluginName, Config_App.Current.Game,
                                              _dataPath, _pluginManager, npcFormIDs, hasUnsaved, Nothing)
                Dim preview = _renderHost?.PreviewCtl
                Dim requested = False
                If preview IsNot Nothing AndAlso Not preview.IsDisposed Then
                    requested = preview.RequestCapture(
                        Sub(bmp As Bitmap, why As String)
                            If Not dialogOpen OrElse dlg.IsDisposed Then
                                bmp?.Dispose()
                                Return
                            End If
                            previewShot = bmp
                            dlg.SetPreviewImage(bmp)
                        End Sub) = PreviewControl.CaptureRequestResult.Accepted
                End If
                dlg.PreviewPending = requested
                If dlg.ShowDialog(Me) = DialogResult.OK Then
                    SetStatus($"FOMOD exported: {dlg.ExportedZipPath}")
                End If
            End Using
        Finally
            dialogOpen = False
            ' The dialog only borrows the bitmap (PictureBox + PNG encode happen while it's open).
            previewShot?.Dispose()
        End Try
    End Sub

    ''' <param name="rerollLeveled">True SOLO para los gestos que el usuario entiende como "sortea de
    ''' nuevo": <c>ButtonRandomNPC</c> y <see cref="RerollFromSelection"/>. El resto ANCLA a la hoja que
    ''' esta en pantalla. NO se implementa borrando <c>LastRenderedState</c>: ese campo lo leen el
    ''' fast-path de tints, el swatch de pelo, ComputeBodyEditAvailability, ReloadCurrentNpcFull y
    ''' ButtonEditFace_Click.</param>
    Private Async Sub LoadNPCOnDemandAsync(npc As NPC_Data, requestVersion As Integer,
                                           Optional rerollLeveled As Boolean = False)
        Try
            Dim _swL As System.Diagnostics.Stopwatch = If(Logger.Enabled, System.Diagnostics.Stopwatch.StartNew(), Nothing)
            SetStatus($"Loading assets for {TextoDeNpc(npc)}...")
            Await EnsureAssetDictionaryAsync()
            Logger.LogLazy(Function() $"[PERF-L] EnsureAssetDictionary @ {_swL.ElapsedMilliseconds}ms")
            If requestVersion <> _previewRequestVersion Then Return

            SetStatus($"Resolving {TextoDeNpc(npc)}...")
            Dim baseState As NPCVisualState = Nothing
            ' `Reroll` sólo en los dos gestos de azar. El resto es el clic en la sección 1 (o su re-render, RenderFromCurrentSelection): el
            ' ancla del estado en pantalla de ESTE NPC, sin el contexto de un gesto de la sección 2 (§3q, rev6-20; decisión del usuario del
            ' 9-dic, pre_s7\decisiones_usuario.md:145: el NPC directo, contexto vacío como el juego, 0x14030A18D). Sin estado en pantalla,
            ' Nothing (el resolver no tiene qué anclar).
            ' «Hornear lo que se veia al editar» 2.6.1 (hl-10, hl-12): an NPC with a pending edit appears as it was edited, whatever the way in -
            ' the anchor and its outfit, decided for the three loads by ONE function (AnclaDeLaCarga)
            Dim carga = AnclaDeLaCarga(npc.FormID, _renderHost, If(rerollLeveled, TipoDeCarga.Seccion1Azar, TipoDeCarga.Seccion1))
            ' §3t, the outfit (user decisions of 10-dic, pre_s7\decisiones_usuario.md:148-149, «Conservar el atuendo» and «Sí, también esos
            ' tres»): the click in section 1 on the NPC on screen, choosing it in the tree and the OK of CharGen Options (RenderFromCurrentSelection)
            ' keep the outfit on screen while the NPC's outfit is the same, by the one sede (AtuendoDelGesto). Another NPC has nothing on
            ' screen (AtuendoMostrado = Nothing) and is drawn as always; the random button (rerollLeveled) passes Nothing: it draws again.
            Dim atuendo As (Entradas As List(Of OutfitComboEntry), Reconstruidas As Boolean, Indice As Integer) = Nothing
            Await Task.Run(Sub()
                               Dim r = ResolverLaCarga(npc, _renderHost, carga, Nothing)
                               baseState = r.Estado
                               atuendo = r.Atuendo
                           End Sub)
            Logger.LogLazy(Function() $"[PERF-L] ResolveNPCBaseState+outfit @ {_swL.ElapsedMilliseconds}ms")
            If requestVersion <> _previewRequestVersion Then Return

            _renderHost.CurrentBaseState = baseState
            _currentOutfitEntries = atuendo.Entradas
            If atuendo.Reconstruidas Then OlvidarRespaldoDeRealizacion()

            ' Now that an NPC is selected and resolved, the editor actions can target it.
            ' Paste enable is recomputed against the new state — only stays enabled if the
            ' clipboard's source NPC matched this one's race + gender.
            If InvokeRequired Then
                Invoke(Sub()
                           ButtonLoadLooksmenu.Enabled = True
                           ButtonSaveLooksmenu.Enabled = True
                           ButtonCopyLook.Enabled = True
                           ButtonSavePlugin.Enabled = True
                           ButtonSaveSceneNif.Enabled = True
                       End Sub)
            Else
                ButtonLoadLooksmenu.Enabled = True
                ButtonSaveLooksmenu.Enabled = True
                ButtonCopyLook.Enabled = True
                ButtonSavePlugin.Enabled = True
                ButtonSaveSceneNif.Enabled = True
            End If
            UpdatePasteLookEnabled()
            ' ButtonEditBody.Enabled is decided after render in UpdateEditBodyEnabled when we
            ' know whether the race's RACE.BSMS / body .tri actually carry editable channels.

            ' Re-roll button gates on whether the NPC has LVLN in its template chain.
            ' Gender combo is LVLN-node-only (the gender filter applies to picking a leaf from a
            ' leveled list, not to re-rolling templates of an already-selected NPC), so it stays
            ' disabled here regardless of templates. Enabled in LoadLVLNOnDemandAsync.
            ' Re-roll + gender enable when the NPC has leveled templates OR when this render came from
            ' an NPC multi-selection (the conjunto acts as an ad-hoc leveled list). _selectedNpcFormIDs
            ' is read on the UI thread inside each branch.
            Dim hasLeveledTemplates = NpcHasLeveledTemplates(npc)
            ' pre-S7 paso 6a (rv-67, P-OT-NR «con el boton de azar»; P6-4, pre_s7\decisiones_usuario.md:136 «el azar del NPC re-sortea»): a
            ' direct NPC whose Object Template election can vary can be drawn again too - more than one candidate, or a «Don't Use All» with two
            ' or more possible members (§3q, rev6-14: EncProtectronSubway 1C5A37 has one candidate and twelve collections of two). The
            ' selector's own law (ObjectTemplateSelectorLaw.LaEleccionDelNpcPuedeVariar), not a second one here.
            Dim otSortea = baseState IsNot Nothing AndAlso ObjectTemplateSelectorLaw.LaEleccionDelNpcPuedeVariar(
                baseState.ObjectTemplateCombinations, baseState.AttachParentSlotFormIDs, baseState.RaceFormID, baseState.ObjectTemplateContexto, _pluginManager)
#If DEBUG Then
            ' mutant boton-compuerta-vieja (§3q, [boton-azar-directo]): the gate of before rev6-14, the candidates' count only
            If NpcGateMutant.Activo("boton-compuerta-vieja") AndAlso baseState IsNot Nothing Then
                otSortea = ObjectTemplateSelectorLaw.CantidadDeCandidatas(baseState.ObjectTemplateCombinations, baseState.ObjectTemplateContexto,
                                                                         ObjectTemplateSelectorLaw.Llamador.Npc, _pluginManager) > 1
            End If
#End If
            If InvokeRequired Then
                Invoke(Sub()
                           Dim multiSel = _selectedNpcFormIDs.Count >= 2
                           ButtonRandomNPC.Enabled = hasLeveledTemplates OrElse otSortea OrElse multiSel
                           ComboBoxGender.Enabled = multiSel
                       End Sub)
            Else
                Dim multiSel = _selectedNpcFormIDs.Count >= 2
                ButtonRandomNPC.Enabled = hasLeveledTemplates OrElse otSortea OrElse multiSel
                ComboBoxGender.Enabled = multiSel
            End If

            ' Populate outfit combo (§3t: the entry selected on screen stays selected when its slot was kept)
            PopulateOutfitCombo(atuendo.Indice)
            Logger.LogLazy(Function() $"[PERF-L] pre-render UI work (record details + combos) @ {_swL.ElapsedMilliseconds}ms")

            ' Render with first outfit option
            Await RenderCurrentStateAsync(requestVersion)

        Catch ex As Exception
            SetStatus($"Error: {ex.Message}")
        End Try
    End Sub

    ''' <summary>When a LVLN node is selected, pick a random NPC from the list and render it.</summary>
    ''' <param name="gestoElegido">pre-S7 paso 6e: the leaf chosen in «Variant» for this list (NpcStateResolver.GestoDeLaHojaElegida);
    ''' Nothing = the gesture draws it (the node, the random button, the gender combo, the level change).</param>
    Private Async Sub LoadLVLNOnDemandAsync(lvlnData As Canon.ILvln, requestVersion As Integer, Optional avisoPrevio As String = Nothing,
                                            Optional gestoElegido As NpcStateResolver.GestoDeLista = Nothing)
        Try
            SetStatus($"Picking random NPC from {lvlnData.EditorID}...")
            Await EnsureAssetDictionaryAsync()
            If requestVersion <> _previewRequestVersion Then Return

            ' pre-S7 paso 6b: ONE calculation of the list by the game's law at the session's «List level» (LeveledListLaw; FO4 without a leaf
            ' the default object, SSE «no actor»), with the gender filter over it; its path is the context of the leaf's combination
            Dim gesto As NpcStateResolver.GestoDeLista
            If gestoElegido IsNot Nothing Then
                gesto = gestoElegido
            Else
                gesto = _stateResolver.SortearListaDelArbol(lvlnData)
            End If
            ' rv-87: the node's leaf could not come out at the new «List level» and was rolled again: its notice goes with the gesture's
            If avisoPrevio IsNot Nothing Then gesto = New NpcStateResolver.GestoDeLista(gesto.Hoja, gesto.Contexto, {avisoPrevio}.Concat(gesto.Avisos).ToList())
            Dim pickedFormID = gesto.Hoja
            ' pre-S7 paso 6e: the leaf the bar's «Variant» shows for this list (RearmarVariant), and whether it was chosen by hand in it
            ' (rev6e-11: NumericListLevel_ValueChanged keeps an «[after quest]» leaf only if so)
            _gestoDeLaSeccion2 = (pickedFormID, gestoElegido IsNot Nothing)
            If pickedFormID = 0UI Then
                RearmarVariant()
                ' pre-S7 paso 6c (P-LVLN, propuesta §2.10.4): SSE «no actor» (the reference is deleted, 0x1401DCEE0): the view shows nothing
                ' and the notice
                ClearPreviewImmediate()
                SetStatus(If(gesto.Avisos.Count > 0, String.Join(" | ", gesto.Avisos), $"No NPCs found in {lvlnData.EditorID}"))
                Return
            End If

            Dim npc As NPC_Data = Nothing
            _ctx.NpcCache.TryGetValue(pickedFormID, npc)
            If npc Is Nothing Then
                ' NPC not in cache — parse it on-the-fly
                Dim npcRec = _pluginManager.GetRecord(pickedFormID)
                If npcRec Is Nothing OrElse npcRec.Header.Signature <> "NPC_" Then
                    SetStatus($"Picked FormID {pickedFormID:X8} is not a valid NPC")
                    Return
                End If
                npc = RecordParsers.ParseNPC(npcRec, _pluginManager)
            End If

            PopulateRecordDetails(npc)

            SetStatus($"Resolving {TextoDeNpc(npc)} (from {lvlnData.EditorID})...")
            Dim baseState As NPCVisualState = Nothing
            ' §3t: the outfit by the one sede (AtuendoDelGesto) as a draw (esAzar): the three gestures that reach here are draws.
            ' Reroll: llegar aca YA fue un sorteo (SortearListaDelArbol, mas arriba) y los tres gestos que lo alcanzan —elegir el nodo LVLN,
            ' el boton de azar y el combo de genero— son gestos de azar. «Hornear lo que se veia al editar» 2.6.1-2.6.2 (hl-10; decision del
            ' usuario del 20-dic, «La que edite»): salvo que la hoja sorteada sea un NPC con edicion pendiente, que aparece como se edito, con
            ' el contexto de su ancla (la lista solo eligio que NPC sale). La decide la funcion unica de las tres cargas (AnclaDeLaCarga).
            Dim carga = AnclaDeLaCarga(npc.FormID, _renderHost, TipoDeCarga.Seccion2)
            Dim atuendo As (Entradas As List(Of OutfitComboEntry), Reconstruidas As Boolean, Indice As Integer) = Nothing
            Await Task.Run(Sub()
                               Dim r = ResolverLaCarga(npc, _renderHost, carga, gesto)
                               baseState = r.Estado
                               atuendo = r.Atuendo
                           End Sub)
            If requestVersion <> _previewRequestVersion Then Return

            _renderHost.CurrentBaseState = baseState
            _currentOutfitEntries = atuendo.Entradas
            If atuendo.Reconstruidas Then OlvidarRespaldoDeRealizacion()

            ' Now that an NPC is selected and resolved, the editor actions can target it.
            ' Paste enable is recomputed against the new state — only stays enabled if the
            ' clipboard's source NPC matched this one's race + gender.
            If InvokeRequired Then
                Invoke(Sub()
                           ButtonLoadLooksmenu.Enabled = True
                           ButtonSaveLooksmenu.Enabled = True
                           ButtonCopyLook.Enabled = True
                           ButtonSavePlugin.Enabled = True
                           ButtonSaveSceneNif.Enabled = True
                       End Sub)
            Else
                ButtonLoadLooksmenu.Enabled = True
                ButtonSaveLooksmenu.Enabled = True
                ButtonCopyLook.Enabled = True
                ButtonSavePlugin.Enabled = True
                ButtonSaveSceneNif.Enabled = True
            End If
            UpdatePasteLookEnabled()
            ' ButtonEditBody.Enabled is decided after render in UpdateEditBodyEnabled when we
            ' know whether the race's RACE.BSMS / body .tri actually carry editable channels.

            ' LVLN selections always allow re-randomization
            If InvokeRequired Then
                Invoke(Sub()
                           ButtonRandomNPC.Enabled = True
                           ComboBoxGender.Enabled = True
                       End Sub)
            Else
                ButtonRandomNPC.Enabled = True
                ComboBoxGender.Enabled = True
            End If

            PopulateOutfitCombo()
            Await RenderCurrentStateAsync(requestVersion)

        Catch ex As Exception
            SetStatus($"Error: {ex.Message}")
        End Try
    End Sub

    Private Sub ComboBoxOutfit_SelectedIndexChanged(sender As Object, e As EventArgs) Handles ComboBoxOutfit.SelectedIndexChanged
        UniversoDeLaCarga.Tocado("MainForm.ComboBoxOutfit_SelectedIndexChanged")
        If _suppressOutfitComboEvent Then Return
        If _renderHost Is Nothing Then Return
        If _renderHost.CurrentBaseState Is Nothing Then Return
        Dim requestVersion = Interlocked.Increment(_previewRequestVersion)
        RenderOnDemandAsync(requestVersion)
    End Sub

    Private Sub ButtonReroll_Click(sender As Object, e As EventArgs) Handles ButtonReroll.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonReroll_Click")
        If _renderHost.CurrentBaseState Is Nothing Then Return

        Dim idx = If(ComboBoxOutfit.InvokeRequired,
                     CInt(ComboBoxOutfit.Invoke(Function() ComboBoxOutfit.SelectedIndex)),
                     ComboBoxOutfit.SelectedIndex)
        Dim entry As OutfitComboEntry = Nothing
        If idx >= 0 AndAlso idx < _currentOutfitEntries.Count Then
            entry = _currentOutfitEntries(idx)
        End If

        Dim hasOutfit = entry IsNot Nothing AndAlso entry.SlotKind <> OutfitSlotKind.NoOutfit AndAlso entry.OutfitFormID <> 0UI
        Dim hasObte = _renderHost.CurrentBaseState.HasObjectTemplate
        ' Reroll requires SOMETHING to re-randomize: an outfit (LVLI sample) or an OBTE. pre-S7 paso 6a: the combinations and their
        ' «Don't Use All» are ELECTED by the resolution (ObjectTemplateSelectorLaw) and kept by every gesture that is not a draw; this button
        ' re-samples the outfit (its new ARMO are drawn at render, VestirParaRender). Drawing the NPC's combination again is the random
        ' button's (ButtonRandomNPC_Click, rv-67). Without an outfit nor an OBTE, the button is a no-op.
        If Not hasOutfit AndAlso Not hasObte Then Return

        If hasOutfit Then
            Dim draft = TryGetOutfitDraft(entry.OutfitFormID)
            If draft IsNot Nothing Then
                ' Draft outfit: the lib sampler can't see drafts (GetRecord(0xFF…)=Nothing → empty → naked).
                ' Re-roll the draft's own leveled items (clear the cached realization) and re-resolve through
                ' the draft path.
                ' ⛔ Las keywords de contexto YA NO quedan vacías. Salían vacías porque el sampler del
                ' borrador tiraba las que el de la librería devuelve, no porque un borrador no pueda tenerlas:
                ' sus items por nivel recorren LLKC igual que los de un OTFT real. Con el contexto vacío sólo
                ' aplicaban las combinaciones OBTS `Default`, así que una prenda multi-variante se dibujaba
                ' distinta antes y después de guardar el atuendo.
                RerollDraftLeveled(draft)
                ' Las DOS proyecciones de UNA pasada: no pueden discrepar entre si.
                Dim proy = ProyeccionesDelBorrador(draft)
                entry.SampledArmorFormIDs = proy.Armos
                entry.SampledArmorCaminos = proy.Caminos
            Else
                ' Real OTFT: draw the outfit again with the leveled-list law (rev6-36), on the session's generator at the session's List level
                Dim warnings As New List(Of String)
                Dim picks = OutfitResolver.SampleOutfitWithKeywords(entry.OutfitFormID, _pluginManager, NpcStateResolver.Generador,
                                                                    NpcStateResolver.NivelDeLaSesion, warnings)
                entry.SampledArmorFormIDs = picks.Select(Function(p) p.ArmoFormID).ToList()
                entry.SampledArmorCaminos = CaminosDe(picks)
                For Each w In warnings
                Next
            End If
        End If

        ' Disparar render: the outfit's new sample is dressed by VestirParaRender (its ARMO's elections, pre-S7 paso 6a).
        Dim requestVersion = Interlocked.Increment(_previewRequestVersion)
        RenderOnDemandAsync(requestVersion)
    End Sub

    Private Sub ButtonRandomNPC_Click(sender As Object, e As EventArgs) Handles ButtonRandomNPC.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonRandomNPC_Click")
        ' Multi-selection acts as an ad-hoc leveled list: re-roll a (gender-filtered) random member.
        If _selectedNpcFormIDs.Count >= 2 Then
            ResortearPrendasDelBoton()
            RerollFromSelection()
            Return
        End If

        Dim selectedNode = TreeViewNPCs.FilaEnfocadaActual()
        If selectedNode Is Nothing Then Return

        ' If selected node is a LVLN, re-pick a random NPC from it.
        ' ⛔ SÓLO CON EL LOTE VACÍO. Antes alcanzaba con que la fila enfocada fuera un LVLN, y eso era
        ' inalcanzable con un lote no vacío porque elegir una fila de LVLN vacía `_selectedNpcFormIDs`.
        ' Ahora el foco puede llegar a un LVLN por un COLAPSO (ver `VirtualTreeList.AlternarFila`) con el
        ' lote intacto, y sin esta guarda el botón sortearía otro NPC de la lista y lo renderizaría
        ' mientras el lote sigue apuntando al que el usuario eligió.
        Dim lvlnData = TryCast(selectedNode.Tag, Canon.ILvln)
        If lvlnData IsNot Nothing AndAlso _selectedNpcFormIDs.Count = 0 Then
            ResortearPrendasDelBoton()
            Dim requestVersion = Interlocked.Increment(_previewRequestVersion)
            LoadLVLNOnDemandAsync(lvlnData, requestVersion)
            Return
        End If

        ' Re-resolve the SAME NPC — the LVLN in its template chain will produce
        ' different random picks (different face/gender) each time.
        Dim npc = TryCast(selectedNode.Tag, NPC_Data)
        If npc Is Nothing Then Return

        ResortearPrendasDelBoton()
        Dim requestVersion2 = Interlocked.Increment(_previewRequestVersion)
        ' El boton de azar SI re-sortea: es su unico trabajo. Sin este True el ancla lo dejaria mudo.
        LoadNPCOnDemandAsync(npc, requestVersion2, rerollLeveled:=True)
    End Sub

    ' ===================================================================================================================================
    ' pre-S7 paso 6e: «Slot» / «Variant» / «Outfit variant» (propuesta_pre_s7.md §2.10.4 «El desplegable»; plan «6e»; user decisions Q6 of
    ' 6-dic and P6e-1 of 11-dic, pre_s7\decisiones_usuario.md:161). What they list and what a choice anchors live in NpcStateResolver
    ' (ModeloDeVariant / ModeloDeVariantDeLista / PinDeLaEleccion / GestoDeLaHojaElegida); here only the controls.
    ' ===================================================================================================================================
    ''' <summary>What the bar shows now (Nothing = nothing to choose).</summary>
    Private _modeloDeVariant As ModeloDeVariant
    ''' <summary>The «Slot» chosen for the NPC <see cref="_raizDeVariant"/> («Calc For Each Template»).</summary>
    Private _ranuraDeVariant As Integer
    Private _raizDeVariant As UInteger
    ''' <summary>The leaf of the section-2 gesture on screen (the default object, or 0 for no actor) and whether it was chosen by hand in
    ''' «Variant» (rev6e-11; else the gesture drew it).</summary>
    Private _gestoDeLaSeccion2 As (Hoja As UInteger, AMano As Boolean)
    ''' <summary>True while the controls are filled (their events are not the user's).</summary>
    Private _armandoVariant As Boolean

    ''' <summary>The label of an entry: the tree's (EtiquetaDeNpc, propuesta §2.10.4), else the EditorID.</summary>
    Friend Function EtiquetaDeHoja(fid As UInteger) As (Nombre As String, Detalle As String)
        Dim n = If(_ctx Is Nothing, Nothing, _ctx.GetParsedNpc(fid))
        If n IsNot Nothing Then Return NpcDisplayHelpers.PartesDeLaEtiqueta(n, NombreDeLaFila(n))
        Dim r = If(fid = 0UI OrElse _pluginManager Is Nothing, Nothing, _pluginManager.GetRecord(fid))
        If r IsNot Nothing AndAlso Not String.IsNullOrEmpty(r.EditorID) Then Return (r.EditorID, $"({fid:X8})")
        Return (fid.ToString("X8"), "")
    End Function

    ''' <summary>The text the bar shows over the dropdowns while 2 or more NPC are selected (propuesta §2.10.4).</summary>
    Friend Const TextoDeVariantEnMultiseleccion As String = "Select one NPC to choose its variant."

    ''' <summary>Re-arms the bar's «Slot» / «Variant» / «Outfit variant» from what is on screen: the focused leveled list of section 2
    ''' (with the multi-selection empty), else the published state of the main view. Each dropdown with its label appears only
    ''' when it has more than one entry (19-dic, the user). With 2 or more NPC selected those are DISABLED, not hidden, and the bar says why with the tooltip
    ''' «Select one NPC to choose its variant.» on the panel (rev6e-08: a disabled control receives no mouse and shows no tooltip; the
    ''' mouse over it goes to its enabled parent, PanelVariant).</summary>
    Friend Sub RearmarVariant()
        If InvokeRequired Then BeginInvoke(New Action(AddressOf RearmarVariant)) : Return
        Dim multi = _selectedNpcFormIDs.Count >= 2
        Dim m As ModeloDeVariant = Nothing
        Try
            m = ModeloDeVariantEnPantalla(multi)
        Catch ex As Exception
            ' rev6e-10: the bar is built inside the render's publication (PublicarEstadoMostrado, every render of the app): a failure here is
            ' logged and the bar shows nothing to choose, the publication goes on
            Logger.Log($"[Variant] the bar could not be built: {ex}")
            m = Nothing
        End Try
        _modeloDeVariant = m
        _armandoVariant = True
        PanelVariant.SuspendLayout()
        Try
            ArmarLaBarraDeVariant(m, multi)
        Catch ex As Exception
            ' rev6e-14: the bar's part (the combos, their widths - AnchoParaElTextoEntero, GetComboBoxInfo - and tooltips) inside the same
            ' protection as the model's (rev6e-10): logged, the bar shows nothing to choose, the publication goes on
            Logger.Log($"[Variant] the bar could not be laid out: {ex}")
            _modeloDeVariant = Nothing
            For Each c As Control In {LabelVariantSlot, ComboBoxVariantSlot, LabelVariant, ComboBoxVariant, LabelOutfitVariant, ComboBoxOutfitVariant}
                c.Visible = False
            Next
        Finally
            PanelVariant.ResumeLayout(True)
            _armandoVariant = False
        End Try
    End Sub

    ''' <summary>The bar's part of <see cref="RearmarVariant"/> (the combos from the model <paramref name="m"/>; Nothing = nothing to
    ''' choose).</summary>
    Private Sub ArmarLaBarraDeVariant(m As ModeloDeVariant, multi As Boolean)
        ' «Slot» only while «Variant» is a slot's dropdown (P6e-1); the legendary-only «Variant» (P6e-2) has no slot
        Dim conSlot = m IsNot Nothing AndAlso m.CalcEach AndAlso m.Principal IsNot Nothing AndAlso m.Ranuras.Contains(m.Principal.Ranura)
        ComboBoxVariantSlot.BeginUpdate()
        Try
            ComboBoxVariantSlot.Items.Clear()
            If conSlot Then
                ' rev6e-09: the slot's name by its one seat (NpcStateResolver.NombreDeRanura, the dropdowns' tooltips and the notices)
                For Each c In m.Ranuras : ComboBoxVariantSlot.Items.Add(NpcStateResolver.NombreDeRanura(c)) : Next
                ComboBoxVariantSlot.SelectedIndex = m.Ranuras.IndexOf(m.Principal.Ranura)
            End If
        Finally
            ComboBoxVariantSlot.EndUpdate()
        End Try
        ToolTipVariant.SetToolTip(ComboBoxVariantSlot, If(conSlot, TextoDelSlot, Nothing))
        MostrarEnLaBarra(LabelVariantSlot, ComboBoxVariantSlot, multi)
        Dim principal = If(m Is Nothing, Nothing, m.Principal)
        LlenarDesplegableDeVariant(ComboBoxVariant, principal)
        MostrarEnLaBarra(LabelVariant, ComboBoxVariant, multi)
        Dim outfit = If(m Is Nothing, Nothing, m.OutfitVariant)
        LlenarDesplegableDeVariant(ComboBoxOutfitVariant, outfit)
        MostrarEnLaBarra(LabelOutfitVariant, ComboBoxOutfitVariant, multi)
        Dim textoMulti As String = If(multi, TextoDeVariantEnMultiseleccion, Nothing)
#If DEBUG Then
        ' mutant variant-tooltip-en-el-combo (rev6e-08, CierreEnLoteNpcGate --variant-elegir [variant-multiseleccion]): the text goes on the
        ' disabled combo, which receives no mouse (the defect of rev6e-08)
        If NpcGateMutant.Activo("variant-tooltip-en-el-combo") Then
            If multi Then ToolTipVariant.SetToolTip(ComboBoxVariant, textoMulti)
            textoMulti = Nothing
        End If
#End If
        ToolTipVariant.SetToolTip(PanelVariant, textoMulti)
        For Each l In {LabelVariantSlot, LabelVariant, LabelOutfitVariant}
            ToolTipVariant.SetToolTip(l, textoMulti)
        Next
    End Sub

    ''' <summary>The bar's model of what is on screen (see <see cref="RearmarVariant"/>); Nothing = nothing to choose (no resolver yet, the
    ''' load running, no published state).</summary>
    Private Function ModeloDeVariantEnPantalla(multi As Boolean) As ModeloDeVariant
        If _stateResolver Is Nothing OrElse CargaEnCurso Then Return Nothing
        Dim lvln = If(multi, Nothing, TryCast(TreeViewNPCs.FilaEnfocadaActual()?.Tag, Canon.ILvln))
        If lvln IsNot Nothing Then Return _stateResolver.ModeloDeVariantDeLista(lvln, _gestoDeLaSeccion2.Hoja, AddressOf EtiquetaDeHoja)
        Dim st = If(_renderHost Is Nothing, Nothing, _renderHost.LastRenderedState)
        Dim npc = If(st Is Nothing, Nothing, _ctx.GetParsedNpc(st.RootNpcFormID))
        If npc Is Nothing Then Return Nothing
        If npc.FormID <> _raizDeVariant Then _raizDeVariant = npc.FormID : _ranuraDeVariant = -1
        Return _stateResolver.ModeloDeVariant(st, npc, _ranuraDeVariant, AddressOf EtiquetaDeHoja)
    End Function

    ''' <summary>One dropdown of the bar with its label: shown only when it has MORE THAN ONE entry (19-dic, the user), disabled with 2 or more
    ''' NPC selected; its column of PanelVariant shares the row's width in proportion to what the dropdown needs to show its longest entry
    ''' whole (<see cref="AnchoParaElTextoEntero"/>; when the row has room for all, each one shows every entry whole; none while hidden).</summary>
    Private Sub MostrarEnLaBarra(etiqueta As Label, cb As ComboBox, multi As Boolean)
        Dim visible = cb.Items.Count > 1
#If DEBUG Then
        ' mutant variant-siempre-visible (CierreEnLoteNpcGate --variant-elegir [variant-barra]): shown with nothing to choose
        If NpcGateMutant.Activo("variant-siempre-visible") Then visible = True
#End If
        etiqueta.Visible = visible
        cb.Visible = visible
        cb.Enabled = visible AndAlso Not multi
        ' «Variant» / «Outfit variant» are owner-drawn only while enabled (the open list shows more than the closed box, TextoDeLaEntrada):
        ' disabled, Windows draws them as the other disabled combos of the bar (the closed text is the entry's own, OpcionDeVariant.ToString)
        If cb IsNot ComboBoxVariantSlot Then
            Dim modo = If(cb.Enabled, DrawMode.OwnerDrawFixed, DrawMode.Normal)
            If cb.DrawMode <> modo Then cb.DrawMode = modo
        End If
        PanelVariant.ColumnStyles(PanelVariant.GetColumn(cb)) = If(visible, New ColumnStyle(SizeType.Percent, AnchoParaElTextoEntero(cb) + cb.Margin.Horizontal),
                                                                   New ColumnStyle(SizeType.Absolute, 0F))
    End Sub

    ''' <summary>The tooltip of the bar's «Slot» dropdown (shown only with «Calc For Each Template», P6e-1).</summary>
    Friend Const TextoDelSlot As String = "The template slot whose leveled list Variant chooses from (Calc For Each Template)."

    ''' <summary>The tooltip of the bar's «List level» (P-NIVEL).</summary>
    Friend Const TextoDelListLevel As String = "The level the leveled lists are calculated at (the player's level in the game)."

    ''' <summary>The tooltips of the bar's «List level». The row's widths are the layout's (MainForm.Designer: PanelListas, the preview and
    ''' gender columns AutoSize; PanelVariant shares the rest).</summary>
    Private Sub RotularListLevel()
        ToolTipVariant.SetToolTip(NumericListLevel, TextoDelListLevel)
        ToolTipVariant.SetToolTip(LabelListLevel, TextoDelListLevel)
    End Sub

    <Runtime.InteropServices.StructLayout(Runtime.InteropServices.LayoutKind.Sequential)>
    Private Structure RectWin32
        Public Left As Integer, Top As Integer, Right As Integer, Bottom As Integer
    End Structure

    <Runtime.InteropServices.StructLayout(Runtime.InteropServices.LayoutKind.Sequential)>
    Private Structure ComboBoxInfoWin32
        Public CbSize As Integer
        Public RcItem As RectWin32
        Public RcButton As RectWin32
        Public StateButton As Integer
        Public HwndCombo As IntPtr
        Public HwndItem As IntPtr
        Public HwndList As IntPtr
    End Structure

    <Runtime.InteropServices.DllImport("user32.dll")>
    Private Shared Function GetComboBoxInfo(hWnd As IntPtr, ByRef pcbi As ComboBoxInfoWin32) As <Runtime.InteropServices.MarshalAs(Runtime.InteropServices.UnmanagedType.Bool)> Boolean
    End Function

    ''' <summary>12-dic: THE ONE COUNT of the width a closed combo of the bar needs to show its longest closed text whole: the entry's text with the
    ''' combo's font (TextRenderer, the GDI text the combo draws) plus everything of the combo that is not its text area - its width less the
    ''' width of the item rectangle Windows reports (GetComboBoxInfo, rcItem: borders, the drop button and its theme). The layout of the bar
    ''' and the --variant-barrido measurement read it.</summary>
    Friend Shared Function AnchoParaElTextoEntero(cb As ComboBox) As Integer
        Dim texto = 0
        For Each it In cb.Items
            texto = Math.Max(texto, AnchoDelTextoDeLaEntrada(it, True, cb.Font))
        Next
        Dim info As New ComboBoxInfoWin32 With {.CbSize = Runtime.InteropServices.Marshal.SizeOf(Of ComboBoxInfoWin32)()}
        If Not GetComboBoxInfo(cb.Handle, info) Then Throw New ComponentModel.Win32Exception()
        Return texto + (cb.Width - (info.RcItem.Right - info.RcItem.Left))
    End Function

    ''' <summary>12-dic (user decision: «Name [mark]» in the closed «Variant» / «Outfit variant»): THE ONE SEAT of the text of an entry of
    ''' the bar's combos - the closed box (<paramref name="cerrado"/>) shows <see cref="OpcionDeVariant.Corto"/>, the open list
    ''' <see cref="OpcionDeVariant.Texto"/> (with the EDID and the FormID); any other item its own text. The owner-drawn combos
    ''' (<see cref="DibujarEntradaDeVariant"/>), <see cref="AnchoParaElTextoEntero"/> and the open list's width read it.</summary>
    Friend Shared Function TextoDeLaEntrada(item As Object, cerrado As Boolean) As String
        Dim o = TryCast(item, OpcionDeVariant)
        If o Is Nothing Then Return If(item Is Nothing, "", item.ToString())
#If DEBUG Then
        ' mutant variant-rotulo-largo (EstadoAbGate --variant-barrido [variant-rotulo], CierreEnLoteNpcGate [variant-barra]): the whole entry
        ' in the closed box (the cut of 12-dic)
        If NpcGateMutant.Activo("variant-rotulo-largo") Then Return o.Texto
#End If
        Return If(cerrado, o.Corto, o.Texto)
    End Function

    ''' <summary>The flags the bar's entries are MEASURED with: those they are drawn with, less EndEllipsis. With EndEllipsis and no proposed
    ''' width (Size.Empty) Windows measures the text already shortened («F…» for «Full Character»: 25 px instead of 80), which left the
    ''' combos of the bar 48 px wide (19-dic, reported by the user).</summary>
    Private Const FormatoDeMedida As TextFormatFlags = TextFormatFlags.Left Or TextFormatFlags.VerticalCenter Or TextFormatFlags.SingleLine Or TextFormatFlags.NoPrefix

    ''' <summary>The flags the bar's entries are DRAWN with (<see cref="DibujarEntradaDeVariant"/>). rev6e-14: EndEllipsis - with a narrow
    ''' window the closed text ends in «…» (the whole entry stays in the tooltip).</summary>
    Private Const FormatoDeEntrada As TextFormatFlags = FormatoDeMedida Or TextFormatFlags.EndEllipsis

    ''' <summary>THE ONE COUNT of the width of an entry's whole text (the closed combo, <see cref="AnchoParaElTextoEntero"/>, and the open
    ''' list, <see cref="LlenarDesplegableDeVariant"/>).</summary>
    Private Shared Function AnchoDelTextoDeLaEntrada(item As Object, cerrado As Boolean, fuente As Font) As Integer
        Dim formato = FormatoDeMedida
#If DEBUG Then
        ' mutant variant-mide-con-puntos (CierreEnLoteNpcGate --variant-elegir [variant-ancho]): the text measured already shortened (the
        ' defect of 19-dic)
        If NpcGateMutant.Activo("variant-mide-con-puntos") Then formato = FormatoDeEntrada
#End If
        Return TextRenderer.MeasureText(TextoDeLaEntrada(item, cerrado), fuente, Size.Empty, formato).Width
    End Function

    ''' <summary>«Variant» / «Outfit variant» are owner-drawn (12-dic): the closed box (ComboBoxEdit) with the short text, the open list with
    ''' the whole entry; disabled, in the system's gray.</summary>
    Private Sub DibujarEntradaDeVariant(sender As Object, e As DrawItemEventArgs) Handles ComboBoxVariant.DrawItem, ComboBoxOutfitVariant.DrawItem
        e.DrawBackground()
        If e.Index >= 0 Then
            Dim cb = DirectCast(sender, ComboBox)
            Dim cerrado = (e.State And DrawItemState.ComboBoxEdit) <> 0
            Dim color = If((e.State And DrawItemState.Disabled) <> 0, SystemColors.GrayText, e.ForeColor)
            TextRenderer.DrawText(e.Graphics, TextoDeLaEntrada(cb.Items(e.Index), cerrado), e.Font, e.Bounds, color, FormatoDeEntrada)
        End If
        e.DrawFocusRectangle()
    End Sub

    ''' <summary>The tooltip of a dropdown of the bar (12-dic): what it lists (<see cref="DesplegableDeVariant.Tooltip"/>) and the entry
    ''' on screen whole, with its EDID and FormID.</summary>
    Friend Shared Function TooltipDelDesplegable(d As DesplegableDeVariant) As String
        If d Is Nothing Then Return Nothing
        If d.Elegida < 0 OrElse d.Elegida >= d.Opciones.Count Then Return d.Tooltip
        Return d.Tooltip & Environment.NewLine & TextoDeLaEntrada(d.Opciones(d.Elegida), False)
    End Function

    Private Sub LlenarDesplegableDeVariant(cb As ComboBox, d As DesplegableDeVariant)
        cb.BeginUpdate()
        Try
            cb.Items.Clear()
            If d IsNot Nothing Then
                For Each o In d.Opciones : cb.Items.Add(o) : Next
                cb.SelectedIndex = d.Elegida
                ' the list opens as wide as its longest WHOLE entry (TextoDeLaEntrada, open; the closed combo shares the row with the others):
                ' the text, the list's vertical scroll bar and its border (system metrics)
                Dim ancho = 0
                For Each o In d.Opciones
                    ancho = Math.Max(ancho, AnchoDelTextoDeLaEntrada(o, False, cb.Font))
                Next
                cb.DropDownWidth = Math.Max(1, ancho + SystemInformation.VerticalScrollBarWidth + 2 * SystemInformation.BorderSize.Width)
            End If
        Finally
            cb.EndUpdate()
        End Try
        ToolTipVariant.SetToolTip(cb, TooltipDelDesplegable(d))
    End Sub

    Private Sub ComboBoxVariantSlot_SelectedIndexChanged(sender As Object, e As EventArgs) Handles ComboBoxVariantSlot.SelectedIndexChanged
        If _armandoVariant OrElse _modeloDeVariant Is Nothing Then Return
        Dim i = ComboBoxVariantSlot.SelectedIndex
        If i < 0 OrElse i >= _modeloDeVariant.Ranuras.Count Then Return
        _ranuraDeVariant = _modeloDeVariant.Ranuras(i)
        RearmarVariant()
    End Sub

    Private Sub ComboBoxVariant_SelectionChangeCommitted(sender As Object, e As EventArgs) Handles ComboBoxVariant.SelectionChangeCommitted
        ElegirVariant(_modeloDeVariant?.Principal, TryCast(ComboBoxVariant.SelectedItem, OpcionDeVariant))
    End Sub

    Private Sub ComboBoxOutfitVariant_SelectionChangeCommitted(sender As Object, e As EventArgs) Handles ComboBoxOutfitVariant.SelectionChangeCommitted
        Dim d = _modeloDeVariant?.OutfitVariant
#If DEBUG Then
        ' mutant variant-outfit-al-principal (rev6e-04, CierreEnLoteNpcGate --variant-elegir outfit:...): «Outfit variant» chooses with the
        ' «Variant» dropdown's model (the miswiring the gesture's check has to catch)
        If NpcGateMutant.Activo("variant-outfit-al-principal") Then d = _modeloDeVariant?.Principal
#End If
        ElegirVariant(d, TryCast(ComboBoxOutfitVariant.SelectedItem, OpcionDeVariant))
    End Sub

    ''' <summary>A choice in a dropdown: a gesture that is not a draw (propuesta §2.10.4 «Elegir»). A list of section 2: its leaf is the
    ''' gesture's (GestoDeLaHojaElegida); an NPC: the anchor of the choice (PinDeLaEleccion), resolved like any repaint.</summary>
    Private Sub ElegirVariant(d As DesplegableDeVariant, opcion As OpcionDeVariant)
        Dim m = _modeloDeVariant
        If _armandoVariant OrElse m Is Nothing OrElse d Is Nothing OrElse opcion Is Nothing OrElse CargaEnCurso Then Return
        UniversoDeLaCarga.Tocado("MainForm.ElegirVariant")
        If m.Lvln IsNot Nothing Then
            Dim gesto = _stateResolver.GestoDeLaHojaElegida(m.Lvln, opcion)
            Dim v = Interlocked.Increment(_previewRequestVersion)
            LoadLVLNOnDemandAsync(m.Lvln, v, gestoElegido:=gesto)
            Return
        End If
        Dim st = If(_renderHost Is Nothing, Nothing, _renderHost.LastRenderedState)
        Dim npc = _ctx.GetParsedNpc(m.RaizFormID)
        If st Is Nothing OrElse npc Is Nothing OrElse st.RootNpcFormID <> npc.FormID Then Return
        Dim pin = _stateResolver.PinDeLaEleccion(st, npc, m, d, opcion)
        Dim version = Interlocked.Increment(_previewRequestVersion)
        Dim t = LoadNPCOnDemandAsyncFromExisting(npc, version, pinElegido:=pin)
    End Sub

    ''' <summary>pre-S7 paso 6d (user decision of 9-dic, pre_s7\decisiones_usuario.md:143): the NPC's random button draws again the
    ''' combinations of the garments without an election too (the session's store, NpcStateResolver; the same draw as the NPC's, rv-67).
    ''' §3q (rev6-28): only when the button does draw - after its guards (no focused row, a row that is neither a list nor an NPC), so a
    ''' click that does nothing leaves the store as it is.</summary>
    Private Sub ResortearPrendasDelBoton()
#If DEBUG Then
        ' mutant boton-no-resortea (6d, EstadoAbGate --selector [prenda-sin-eleccion]): the button leaves the stored elections as they are
        If NpcGateMutant.Activo("boton-no-resortea") Then Return
#End If
        NpcStateResolver.ResortearPrendasSinEleccion()
    End Sub

    ''' <summary>Changing the gender filter re-rolls the pick: from the multi-selection (ad-hoc
    ''' leveled list) when 2+ NPCs are selected, otherwise from the selected LVLN node. No-op for a
    ''' single plain NPC (the filter only governs random picks).</summary>
    ''' <summary>pre-S7 paso 6c (P-NIVEL, rv-87, rv-92; propuesta §2.10.4): the «List level» of the bar changed. It lives in Config_App
    ''' (saved here, the view's preference; never in a plugin). (1) The row of possible names is re-armed for the NPC whose Base Data chain
    ''' asks a list (<see cref="RearmarFilaDeNombresPorNivel"/>; with the load running, once when it ends). (2) What is on screen is
    ''' re-resolved WITH ITS ANCHOR (a gesture that is not a draw): every anchored election that can still come out at the new level is
    ''' kept; the one that cannot is drawn again and the bar says so. The tree's leveled-list node (section 2) anchors its leaf the same
    ''' way: kept if HojasPosibles of the new level has it, else the node is rolled again with the notice.</summary>
    Private Sub NumericListLevel_ValueChanged(sender As Object, e As EventArgs) Handles NumericListLevel.ValueChanged
        If Not _nivelDeListaListo Then Return
        Dim n = CInt(NumericListLevel.Value)
        If n = NpcStateResolver.NivelDeLaSesion Then Return
        NpcStateResolver.NivelDeLaSesion = n
        Config_App.SaveConfig()
        RearmarFilaDeNombresPorNivel()
        ' F1-H7 (§2.10.8): with the load running, nothing of its universe is read (the tree's focus, the session cache); the row is the
        ' load's to re-arm when it ends, and nothing is on screen yet
        If CargaEnCurso Then Return
        UniversoDeLaCarga.Tocado("MainForm.NumericListLevel_ValueChanged")
        Dim mostrado = If(_renderHost Is Nothing, Nothing, _renderHost.LastRenderedState)
        If mostrado Is Nothing Then Return
        Dim lvln = TryCast(TreeViewNPCs.FilaEnfocadaActual()?.Tag, Canon.ILvln)
        If lvln IsNot Nothing AndAlso _selectedNpcFormIDs.Count = 0 Then
            Dim juego = LeveledListLaw.JuegoDe(lvln)
            ' the one rule of an anchored leaf (NpcStateResolver.PuedeSalirAnclada; 6e: a marked leaf is kept while it can come out with
            ' another value of a global at the new level, only if it was chosen by hand in «Variant», rev6e-11)
            Dim aMano = _gestoDeLaSeccion2.AMano
#If DEBUG Then
            ' mutant seccion2-sorteada-a-mano (rev6e-13, CierreEnLoteNpcGate --lvln <final list> --variant-elegir - --nivel-cambia N
            ' [variant-nivel]): the node's drawn leaf taken as chosen by hand - an «[after quest]»-only one is kept (the defect of rev6e-11)
            If NpcGateMutant.Activo("seccion2-sorteada-a-mano") Then aMano = True
#End If
            Dim puede = NpcStateResolver.PuedeSalirAnclada(_stateResolver.LeyDeListas(juego, n), lvln.FormID, mostrado.RootNpcFormID,
                                                           LeveledListLaw.HojaPorDefecto(_pluginManager, juego), aMano).Puede
            If Not puede Then
                Dim v = Interlocked.Increment(_previewRequestVersion)
                LoadLVLNOnDemandAsync(lvln, v, $"{lvln.EditorID}: leaf cannot come out at list level {n}; re-rolled.")
                Return
            End If
        End If
        Dim npc = _ctx.GetParsedNpc(mostrado.RootNpcFormID)
        If npc Is Nothing Then Return
        Dim version = Interlocked.Increment(_previewRequestVersion)
        Dim t = LoadNPCOnDemandAsyncFromExisting(npc, version)
    End Sub

    Private Sub ComboBoxGender_SelectedIndexChanged(sender As Object, e As EventArgs) Handles ComboBoxGender.SelectedIndexChanged
        UniversoDeLaCarga.Tocado("MainForm.ComboBoxGender_SelectedIndexChanged")
        If _selectedNpcFormIDs.Count >= 2 Then
            RerollFromSelection()
            Return
        End If
        ' Misma guarda que ButtonRandomNPC_Click: el foco puede quedar en un LVLN por un colapso con el
        ' lote intacto, y ahí el que manda es el lote.
        Dim lvln = TryCast(TreeViewNPCs.FilaEnfocadaActual()?.Tag, Canon.ILvln)
        If lvln IsNot Nothing AndAlso _selectedNpcFormIDs.Count = 0 Then
            Dim v = Interlocked.Increment(_previewRequestVersion)
            LoadLVLNOnDemandAsync(lvln, v)
        End If
    End Sub

    Private Sub ButtonLightRig_Click(sender As Object, e As EventArgs) Handles ButtonLightRig.Click
        ' S5 F4.6 (D-S5-3): la casilla "Render hidden segments" esta habilitada tambien aca; su default (apagada) lo declara Program.vb.
        ' Using: ShowDialog NO dispone el form. Sin esto, cada apertura del dialogo compartido filtra
        ' los handles de una pestana entera de NUD, sliders y swatches; el Finally solo saca handlers.
        ' rev-98: NPC Manager's main view is the composite one (the actor's pieces): the dialog's box is that class's.
        Using form As New LightRigForm(HiddenSegmentsView.Composite)
            ' shadows v3 §10.5 #8: the active view's size, for the memory notice's line of the visibility target (and Skyrim SE's AO intermediate)
            If _previewControl IsNot Nothing Then form.ActiveViewSize = _previewControl.ClientSize
            AddHandler form.LightsChanged, AddressOf OnLightRigChanged
            AddHandler form.RenderSettingsChanged, AddressOf OnRenderSettingsChanged
            Try
                form.ShowDialog(Me)
            Finally
                RemoveHandler form.LightsChanged, AddressOf OnLightRigChanged
                RemoveHandler form.RenderSettingsChanged, AddressOf OnRenderSettingsChanged
            End Try
        End Using
    End Sub

    Private Sub OnLightRigChanged()
        If _previewControl IsNot Nothing AndAlso Not _previewControl.IsDisposed Then
            _previewControl.UpdateRequired = True
            _previewControl.Update()
        End If
    End Sub

    ''' <summary>La pestana Rendering toca cosas que NO se arreglan repintando (recalculo de normales,
    ''' welding, skinning): hay que re-correr el pipeline con la geometria marcada sucia.</summary>
    Private Sub OnRenderSettingsChanged()
        If _previewControl Is Nothing OrElse _previewControl.IsDisposed Then Return
        ' Toda la logica vive en la libreria: los ajustes de render estan duplicados como estado del
        ' PreviewModel, y sin empujarlos la casilla no hace nada visible (el piso no: lo lee del config).
        _previewControl.ApplyRenderSettingsFromConfig()
    End Sub

    Private Async Sub RenderOnDemandAsync(requestVersion As Integer)
        Try
            Await RenderCurrentStateAsync(requestVersion)
        Catch ex As Exception
            SetStatus($"Error: {ex.Message}")
        End Try
    End Sub

    ''' <param name="indice">The entry to select (§3t: a gesture that is not a draw keeps the one selected on screen,
    ''' <see cref="AtuendoDelGesto"/>); 0 for every other caller, as always.</param>
    Private Sub PopulateOutfitCombo(Optional indice As Integer = 0)
        If InvokeRequired Then
            Invoke(Sub() PopulateOutfitCombo(indice))
            Return
        End If

        _suppressOutfitComboEvent = True
        ComboBoxOutfit.Items.Clear()
        If _currentOutfitEntries.Count = 0 Then
            ComboBoxOutfit.Items.Add("(no outfit)")
            ComboBoxOutfit.SelectedIndex = 0
        Else
            For Each entry In _currentOutfitEntries
                ComboBoxOutfit.Items.Add(entry.Label)
            Next
            ComboBoxOutfit.SelectedIndex = If(indice >= 0 AndAlso indice < _currentOutfitEntries.Count, indice, 0)
        End If
        _suppressOutfitComboEvent = False
    End Sub


    ''' <summary>The outfit entry to render for a host. The MAIN host reads the entry selected in
    ''' <c>ComboBoxOutfit</c> (backed by <c>_currentOutfitEntries</c>). Editor / outfit-picker hosts read
    ''' the Default entry (index 0) of their own <see cref="NpcRenderHost.OutfitEntries"/>, so they never
    ''' depend on — or are perturbed by — the main form's outfit combo selection.</summary>
    Private Function SelectedOutfitEntryForHost(host As NpcRenderHost) As OutfitComboEntry
        If host Is _renderHost Then
            Dim idx = If(ComboBoxOutfit.InvokeRequired,
                         CInt(ComboBoxOutfit.Invoke(Function() ComboBoxOutfit.SelectedIndex)),
                         ComboBoxOutfit.SelectedIndex)
            If idx < 0 OrElse idx >= _currentOutfitEntries.Count Then Return Nothing
            Return _currentOutfitEntries(idx)
        End If
        Dim entries = host.OutfitEntries
        If entries Is Nothing OrElse entries.Count = 0 Then Return Nothing
        Return entries(0)
    End Function

    ''' <summary>⛔⛔ LA SEDE UNICA de "que prendas lleva puestas". Devuelve la realizacion sampleada de la
    ''' entrada que le corresponde a este host y, cuando NO hay ninguna, resuelve el atuendo del estado con
    ''' LA MISMA LEY (<see cref="BuildOutfitComboEntries"/>: el borrador si lo hay, si no el sorteo de la
    ''' OTFT con su contexto de keywords).
    ''' <para>⛔⛔ Esta pregunta tenia DOS dueños. Aca se leia la entrada seleccionada del combo y, si en ese
    ''' instante no habia ninguna --el combo todavia no se repoblo, o la seleccion quedo en -1 entre dos
    ''' renders--, la lista salia vacia y <c>NpcMeshCollector</c> aplicaba su PROPIA ley: leer la OTFT CRUDA
    ''' y mandar sus prendas como si fueran ARMO. Esa segunda ley NO expande listas por nivel, asi que un
    ''' atuendo hecho de LVLI --el caso vanilla de los raiders-- dibujaba CERO piezas: el NPC aparecia
    ''' DESNUDO en el render principal mientras el picker, con su propia resolucion, lo mostraba vestido.
    ''' Reportado en vivo y NO reproducible a voluntad, justamente porque dependia del instante del
    ''' repoblado. Ahora el colector no resuelve atuendos: consume lo que el estado trae de aca.</para>
    ''' <para>⛔⛔ El host MANDA cuando tiene entrada: el preview de una sola pieza del picker es una entrada
    ''' de una prenda y esta funcion no la toca. La rama de abajo es solo para "no hay entrada".</para></summary>
    Friend Function PrendasParaRender(state As NPCVisualState, host As NpcRenderHost) _
            As (Armos As List(Of UInteger), Caminos As Dictionary(Of UInteger, CaminoDeLvli))
        Dim entry As OutfitComboEntry = Nothing
        If host IsNot Nothing Then entry = SelectedOutfitEntryForHost(host)
        If entry IsNot Nothing Then Return (entry.SampledArmorFormIDs, entry.SampledArmorCaminos)
        Dim vacio = (New List(Of UInteger), New Dictionary(Of UInteger, CaminoDeLvli))
        If state Is Nothing Then Return vacio
        ' ⛔⛔ UNA SOLA REALIZACION, Y ESTABLE. Resolver aca vuelve a SORTEAR la OTFT con listas por nivel, asi
        ' que hacerlo en cada render cambiaba las prendas solo. Se sortea UNA vez por atuendo y se reusa hasta
        ' que se instalen entradas nuevas (ahi `OlvidarRespaldoDeRealizacion` la da de baja).
        Dim clave = If(state.DefaultOutfitFormID <> 0UI, state.DefaultOutfitFormID, state.SleepOutfitFormID)
        If clave = 0UI Then Return vacio
        Dim guardada As OutfitComboEntry = Nothing
        SyncLock _respaldoDeRealizacion
            If _respaldoDeRealizacion.TryGetValue(clave, guardada) AndAlso guardada IsNot Nothing Then
                Return (guardada.SampledArmorFormIDs, guardada.SampledArmorCaminos)
            End If
        End SyncLock
        Dim entradas = BuildOutfitComboEntries(state)
        Dim elegida = entradas.FirstOrDefault(Function(e) e.SlotKind = OutfitSlotKind.DefaultOutfit)
        If elegida Is Nothing Then elegida = entradas.FirstOrDefault()
        If elegida Is Nothing Then Return vacio
        SyncLock _respaldoDeRealizacion
            ' Si otro render llego primero, gana el suyo: los dos tienen que dibujar LO MISMO.
            If _respaldoDeRealizacion.TryGetValue(clave, guardada) AndAlso guardada IsNot Nothing Then
                elegida = guardada
            Else
                _respaldoDeRealizacion(clave) = elegida
            End If
        End SyncLock
        Return (elegida.SampledArmorFormIDs, elegida.SampledArmorCaminos)
    End Function

    ''' <summary>⛔⛔ LA SEDE UNICA de "vestir el estado como lo dibuja el render": la realizacion de <see cref="PrendasParaRender"/>
    ''' entra al loadout del estado (las prendas) y a su contexto (ContextoLlkcDeRopa). La llaman el render (RenderCurrentStateAsync) y los
    ''' arneses que reproducen ese render (Tools\OclusionRenderGate: el barrido y los casos vestidos); ola 8, sv-03: estaba copiada
    ''' en dos lugares y un tercero no la llamaba (el NPC salia desnudo en el arnes). Devuelve la realizacion aplicada.</summary>
    Friend Function VestirParaRender(state As NPCVisualState, host As NpcRenderHost) _
            As (Armos As List(Of UInteger), Caminos As Dictionary(Of UInteger, CaminoDeLvli))
        Dim prendas = PrendasParaRender(state, host)
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode bones --vestir: the ARMO the harness puts on (NpcGateMutant.ArmosPuestas), instead of the outfit's.
        ' rev6-36 (U5, --vestir v2): each with its chain's context (pre-S7 paso 7d: the transition keywords are gone)
        If NpcGateMutant.ArmosPuestas IsNot Nothing Then
            Dim dadas = NpcGateMutant.ArmosPuestas.Select(Function(x) New OutfitArmorPick With {.ArmoFormID = x.Armo, .Camino = x.Camino}).ToList()
            prendas = (dadas.Select(Function(p) p.ArmoFormID).ToList(), CaminosDe(dadas))
        End If
#End If
        state.LoadoutArmorFormIDs.AddRange(prendas.Armos)
        ' pre-S7 paso 6a (6.0.2 (c), P-ROPA / P-CASCO, rv-84): EACH WORN ARMO'S COMBINATION, in the outfit's order, after the NPC's (b): the
        ' context of its LVLI chain (rev6-13; null when the outfit brings it directly), the election of the published state kept while it
        ' can come out (ResolveNPCBaseState left the anchors in the state; a random gesture left none), else Ent(n) and its «Don't Use All»
        ' from the game's generator. The elections go back to the host's base state too, so a repaint of the same resolution keeps them.
        Dim base As NPCVisualState = If(host Is Nothing, Nothing, host.CurrentBaseState)
        For Each armoFid In prendas.Armos
            Dim camino As CaminoDeLvli = Nothing
            If prendas.Caminos.TryGetValue(armoFid, camino) Then state.ContextoLlkcDeRopa(armoFid) = camino.Contexto
            Dim rec = _pluginManager.GetRecord(armoFid)
            Dim armoFo4 = If(rec Is Nothing OrElse rec.Header.Signature <> "ARMO", Nothing, TryCast(Canon.CanonRecords.Armo(rec, _pluginManager), Canon.ArmoFO4))
            If armoFo4?.Combinations Is Nothing OrElse armoFo4.Combinations.Count = 0 Then Continue For
            Dim ancla As ObjectTemplateSelectorLaw.Eleccion = Nothing
            state.EleccionesDeRopa.TryGetValue(armoFid, ancla)
            ' rev6-36: the context of its result of the leveled-list law (LeveledListLaw.Calcular: level, epic flag, pairs); null when the outfit
            ' brings it directly (0x14034FC7F..88)
            Dim ctx = If(camino Is Nothing, ObjectTemplateSelectorLaw.Contexto.Nulo, camino.Contexto)
            Dim aviso As String = Nothing
            Dim eleccion As ObjectTemplateSelectorLaw.Eleccion
            ' §3q (rev6-19): each worn ARMO's (c) is one uninterrupted sequence of the session's generator, under its one lock
            Dim gen = NpcStateResolver.Generador
            SyncLock gen.Bloque
                eleccion = ObjectTemplateSelectorLaw.ResolverArmo(armoFo4, ctx, ancla, gen, _pluginManager, aviso)
            End SyncLock
            state.EleccionesDeRopa(armoFid) = eleccion
            If aviso IsNot Nothing Then state.Avisos.Add($"{If(rec.EditorID <> "", rec.EditorID, armoFid.ToString("X8"))}: {aviso}")
            If base IsNot Nothing AndAlso base IsNot state Then
                base.EleccionesDeRopa(armoFid) = eleccion
                If camino IsNot Nothing Then base.ContextoLlkcDeRopa(armoFid) = camino.Contexto
            End If
        Next
        ' §3l: the elections and contexts are of the ARMO WORN by this resolution only. An anchor carries the previous view's (rv-84), and a
        ' gesture that is not a draw can change what is worn (the legendary template's outfit, another Inventory leaf at a new «List level»):
        ' an ARMO no longer worn keeps no election (measured: LvlTriggermanHumanOnlyPistol with its LTPT kept 0FC102's, not worn).
        Dim puestas As New HashSet(Of UInteger)(prendas.Armos)
        For Each d In If(base Is Nothing OrElse base Is state, {state}, {state, base})
            For Each k In d.EleccionesDeRopa.Keys.Where(Function(x) Not puestas.Contains(x)).ToList() : d.EleccionesDeRopa.Remove(k) : Next
            For Each k In d.ContextoLlkcDeRopa.Keys.Where(Function(x) Not puestas.Contains(x)).ToList() : d.ContextoLlkcDeRopa.Remove(k) : Next
        Next
        Return prendas
    End Function

    Private Async Function RenderCurrentStateAsync(requestVersion As Integer, Optional host As NpcRenderHost = Nothing) As Task
        If host Is Nothing Then host = _renderHost
        If host.CurrentBaseState Is Nothing Then Return
        Dim _swR As System.Diagnostics.Stopwatch = If(Logger.Enabled, System.Diagnostics.Stopwatch.StartNew(), Nothing)

        ' Cualquier re-render del preview principal (cualquier path: wrapper, RenderFromCurrentSelection,
        ' etc.) invalida la animación en curso y refresca la barra al NPC actual (CurrentBaseState ya es
        ' el nuevo). Imprescindible para que el combo NO quede con clips de la raza anterior.
        If host Is _renderHost Then RefreshAnimBarForCurrentNpc()
        Logger.LogLazy(Function() $"[PERF-R] RefreshAnimBar @ {_swR.ElapsedMilliseconds}ms")

        ' Build final state with selected outfit
        Dim state = _stateResolver.CloneVisualState(host.CurrentBaseState)
        ' pre-S7 paso 6c (P-LVLN, propuesta §2.10.4: «en SSE la vista no muestra actor y avisa»): a slot's list gave no actor (SSE deletes
        ' the reference, 0x1401DCEE0): nothing is drawn, the state is published (it is what is on screen: anchors and notices) and the bar
        ' shows the notice
        If NpcStateResolver.SinActor(state) Then
            host.PreviewCtl.RenderShapes(Array.Empty(Of IRenderableShape)())
            ' nothing drawn: the render data of the previous NPC goes with it (the morph / pose handlers read them with the state)
            host.LastRenderData = Nothing
            host.LastSkeletonInstance = Nothing
            host.LastShapeToSkel = Nothing
            PublicarEstadoMostrado(host, state)
            SetStatus(String.Join(" | ", state.Avisos))
            Return
        End If
        ' ⛔⛔ UNA sola resolucion del atuendo, la de `PrendasParaRender`, aplicada por su sede `VestirParaRender`. Ver su doc: leer
        ' solo la entrada seleccionada dejaba al NPC desnudo cuando en ese instante no habia ninguna.
        VestirParaRender(state, host)

        ' Gate de FaceGen = RACE.DATA bit 0x2 "FaceGen Head", el discriminador canónico de 0 excepciones
        ' (RaceUtil.RaceSupportsFaceGen) — el MISMO que habilita el botón Edit Face (UpdateEditFaceEnabled),
        ' que gatea el bake (FaceGenBuilder) y que deja entrar las head parts (NpcMeshCollector.
        ' RaceBuildsFaceGenHead). NO usar "¿existe el FaceGeom horneado?" (HasFaceGenAssets) como
        ' heurística: el motor tiene DOS ramas aguas abajo del bit (cargar el NIF horneado o armar la
        ' cabeza desde head parts), así que la falta del NIF elige rama, no apaga el FaceGen.
        ' "Show other gender" (editores ARMA/ARMO): se dibuja una cabeza race-default del género destino, NO
        ' la del NPC fuente (que es la del género ORIGINAL) — ahí sí se suprime el FaceGen a mano.
        Dim useFaceGen = RaceUtil.RaceSupportsFaceGen(state.RaceFormID, _pluginManager) AndAlso Not host.PreviewGenderOverride.HasValue

        ' OnlyFace collect-time filter: editor hosts set host.OnlyFaceCollect=True so their
        ' embedded preview matches MainForm's "Only Face" PreviewMode (skin + outfit skipped at
        ' CollectMeshCandidates, only HeadParts enter the pipeline). For the MainForm host the
        ' value comes from its ComboBoxPreviewMode. Either path funnels into the same flag on
        ' the variant — no parallel rendering paths.
        Dim onlyFaceCollect = host.OnlyFaceCollect OrElse (host Is _renderHost AndAlso CurrentPreviewMode = PreviewMode.OnlyFace)
        Dim onlyOutfitCollect = host.OnlyOutfitCollect

        Dim previewVariant As New PreviewVariantDefinition With {
            .RootNpcFormID = state.FormID,
            .VariantId = 1,
            .DisplayName = $"{NpcManagerFormat.DescribeNpc(_ctx.GetParsedNpc(state.FormID))} | {ComboBoxOutfit.Text}",
            .State = state,
            .UseFaceGen = useFaceGen,
            .OnlyFaceCollect = onlyFaceCollect,
            .OnlyOutfitCollect = onlyOutfitCollect,
            .RaceFilterBypassArmaFormID = host.RaceFilterBypassArmaFormID
        }

        SetStatus($"Rendering {previewVariant.DisplayName}...")
        ' Serialize the CPU compute (no two BuildRenderPlan concurrently) and freeze the render toggles
        ' for the main host while it runs, so a checkbox toggle can't reassign host.Toggles mid-compute
        ' (BuildRenderPlan + the morph resolvers read host.Toggles on the background thread). The gate is
        ' released and the controls re-enabled right after the compute — the GL tail runs on the UI thread.
        Dim plan As RenderPlanResult = Nothing
        Await _renderGate.WaitAsync()
        Logger.LogLazy(Function() $"[PERF-R] render gate acquired @ {_swR.ElapsedMilliseconds}ms")
        Try
            If host Is _renderHost Then SetRenderTogglesEnabled(False)
            plan = Await Task.Run(Function() BuildRenderPlan(previewVariant, host, state, requestVersion))
        Finally
            If host Is _renderHost Then SetRenderTogglesEnabled(True)
            _renderGate.Release()
        End Try
        Logger.LogLazy(Function() $"[PERF-R] BuildRenderPlan (Task.Run) returned @ {_swR.ElapsedMilliseconds}ms")
        If requestVersion <> _previewRequestVersion Then Return
        If plan Is Nothing OrElse plan.RenderData Is Nothing OrElse plan.RenderData.Shapes.Count = 0 Then
            SetStatus($"No meshes found{NpcManagerFormat.BuildWarningSuffix(plan?.RenderData?.Warnings)}")
            Return
        End If
        Dim renderData = plan.RenderData
        Dim inst = plan.Inst
        Dim shapeToSkel = plan.ShapeToSkel
        Dim request = plan.Request
        ' Hide all shapes (RenderHide=True) during load + face tint composition so the user
        ' doesn't see a flash of untinted face. The control stays Visible so GL keeps processing
        ' texture uploads + FBO compositing (tint pipeline NEEDS the control rendering to work).
        ' Cleared by the post-texture-upload hook below (success path → ApplyFaceTintOverlay +
        ' RevealAllShapes) or by the watchdog timeout fallback (textures never finished loading).
        For Each sh In renderData.Shapes
            sh.RenderHide = True
        Next

        ' Wire the post-texture-upload hook BEFORE invoking the render pipeline so the watchdog
        ' deadline armed inside LoadTexturesAsync sees the action. The library guarantees the
        ' callback fires exactly once, on the GL thread, when:
        '   • all background diffuse uploads finished (success branch — bake passes run with
        '     every diffuse already in Textures_Dictionary, then the shapes are revealed),
        '   • OR the deadline elapsed without completion (timeout branch — reveal anyway so
        '     the user sees an untinted preview rather than a permanently blank canvas).
        ' Replaces the legacy PendingTintTimer polling: same observable behaviour, single
        ' source of truth in the render pipeline, no per-app timer machinery.
        Dim capturedState = state
        Dim capturedRenderData = renderData
        Dim capturedHost = host
        ' [TEST: fastpath-skin-softlight] Token check — if the user switches NPCs while the
        ' async upload is pending, _previewRequestVersion advances and this hook would otherwise
        ' bake tints/softlight onto the new NPC's textures using this NPC's state.
        Dim capturedRequestVersion = requestVersion
        host.PreviewCtl.Intent.PostTextureUploadAction = Sub(model)
                                                             UniversoDeLaCarga.Tocado("(lambda en MainForm.RenderCurrentStateAsync MainForm.vb:7030)")
                                                             If capturedHost Is Nothing OrElse capturedHost.IsDisposed Then Return
                                                             If capturedRequestVersion <> _previewRequestVersion Then Return
                                                             _faceTintResolver.ApplyFaceTintOverlay(capturedState, capturedRenderData, capturedHost)
                                                             UpdateSseFoldedToggleAvailability(_faceTintResolver.LastSseFoldWasMandatory)
                                                             RevealAllShapes(capturedHost)
                                                             FinalizeRenderCamera(capturedHost)
                                                         End Sub
        host.PreviewCtl.Intent.PostTextureUploadTimeoutAction = Sub(model)
                                                                    If capturedHost Is Nothing OrElse capturedHost.IsDisposed Then Return
                                                                    If capturedRequestVersion <> _previewRequestVersion Then Return
                                                                    RevealAllShapes(capturedHost)
                                                                    FinalizeRenderCamera(capturedHost)
                                                                End Sub

        host.PreviewCtl.RenderShapes(request)
        Logger.LogLazy(Function() $"[PERF-R] RenderShapes (GL submit) done @ {_swR.ElapsedMilliseconds}ms")

        ' Cache the resolved state + render data + skeleton instance so the morph/pose checkbox
        ' handlers can rebuild the merged pose on demand without re-running the full preview
        ' resolution pipeline. See CheckBoxApplyBoneMorphs_CheckedChanged /
        ' CheckBoxApplyVertexMorphs_CheckedChanged below — they follow the WM granular
        ' Intent.MarkDirty(Pose)/MarkDirty(Morphs) pattern, not a full reload.
        PublicarEstadoMostrado(host, state)
        host.LastRenderData = renderData
        host.LastSkeletonInstance = inst
        host.LastShapeToSkel = shapeToSkel

        ' Publish the morph-name set of the face chargen TRI so EditFace_Form can filter sliders
        ' to only entries the engine could actually apply. Vanilla data is inconsistent for some
        ' races (e.g. HumanChildRace.MorphValues declares Brow/Chin sliders but the HDPT points
        ' at BaseFemaleHeadChargen.tri which has none of those names). Showing those sliders in
        ' the editor would lie to the user. Find the face shape via the same NifShaderType filter
        ' the tint compositor uses, get its chargen TRI path from renderData, parse the TRI for
        ' its morph names. Empty set on miss/error → editor falls back to "show all".
        host.LastFaceTriMorphNames.Clear()
        Try
            Dim faceTriPath As String = ""
            For Each mesh In host.PreviewCtl.Model.meshes
                If mesh Is Nothing OrElse mesh.MeshData Is Nothing OrElse mesh.MeshData.Material Is Nothing Then Continue For
                Dim shape = mesh.MeshData.Shape
                If shape Is Nothing Then Continue For
                Dim mb = mesh.MeshData.Material.MaterialBase
                If mb Is Nothing Then Continue For
                If Not mb.IsEngineFace() Then Continue For
                If renderData.ShapeChargenTriPaths.TryGetValue(shape, faceTriPath) Then Exit For
            Next
            If Not String.IsNullOrEmpty(faceTriPath) Then
                Dim normTri = NameUtils.NormalizeDictionaryKeyWithMeshesPrefix(faceTriPath)
                ' Parse the chargen TRI's morph names once per unique path (deterministic per file);
                ' most actors of a race share BaseFemale/MaleHeadChargen.tri, so this collapses a
                ' per-render BA2 decompress + TriHeadParser to a single cache lookup.
                Dim cachedNames As HashSet(Of String) = _faceTriMorphNamesCache.GetOrAdd(
                    normTri,
                    Function(key)
                        Dim names As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
                        Dim triLoc As FilesDictionary_class.File_Location = Nothing
                        If FilesDictionary_class.Dictionary.TryGetValue(key, triLoc) Then
                            Dim triBytes = triLoc.GetBytes()
                            If triBytes IsNot Nothing AndAlso triBytes.Length > 0 Then
                                Dim triHead = TriHeadParser.ParseTriHeadFromBytes(triBytes)
                                If triHead IsNot Nothing AndAlso triHead.Morphs IsNot Nothing Then
                                    For Each m In triHead.Morphs
                                        If Not String.IsNullOrEmpty(m.Name) Then names.Add(m.Name)
                                    Next
                                End If
                            End If
                        End If
                        Return names
                    End Function)
                For Each n In cachedNames
                    host.LastFaceTriMorphNames.Add(n)
                Next
            End If
        Catch ex As Exception
        End Try

        ' Gate the Edit Body button on whether this race + body actually has any editable channels.
        ' Some races (Ghoul, PowerArmorRace, custom robots) declare no BSMS WeightScale or Range
        ' Modifier and have no body PIRT .tri — opening the editor would show three empty panels.
        UpdateEditBodyEnabled()
        ' Gate the Edit Face button by the same shape as Edit Body: section availability per race
        ' + gender. Skipped entirely when no head parts, no hair colors, no morph presets in the
        ' loaded TRI, no tint groups, and no FacialBoneRegions JSON — opening the editor would
        ' show only empty pickers. La regla vive en UpdateEditFaceEnabled (RaceUtil.RaceSupportsFaceGen).
        UpdateEditFaceEnabled()
        ' Gate the Edit Outfit button: enabled when an NPC with a race is loaded and the load order
        ' has any outfit. The per-race candidate filter is deferred to picker-open (GetOutfitCandidates).
        UpdateEditOutfitEnabled()
        ' Gate the NPC (Traits) editor: enabled whenever a real NPC with a FormID is loaded.
        UpdateEditNpcEnabled()

        ' Face tint compositing + RevealAllShapes are sequenced by the PostTextureUploadAction
        ' wired before RenderShapes (above). The library invokes them on the GL thread once the
        ' background diffuse uploads complete, so the bake passes always see populated Textures_Dictionary
        ' entries. RevealAllShapes is called inside the hook — shapes stay RenderHide=True until then.

        ' pre-S7 paso 6c (rv-87, rv-88, P6-2): the notices of the resolution (an anchor re-rolled, the gender filter with no leaf, the
        ' fallback actor) go to the bar, in English, after the render line
        SetStatus($"Rendered {previewVariant.DisplayName} ({renderData.Shapes.Count} shapes)" &
                  If(state.Avisos.Count = 0, "", " | " & String.Join(" | ", state.Avisos)))
        Logger.LogLazy(Function() $"[PERF-R] ========== RenderCurrentStateAsync TOTAL = {_swR.ElapsedMilliseconds}ms ==========")
    End Function

    ''' <summary>Output of <see cref="BuildRenderPlan"/>: the CPU-computed render data + skeleton/mount
    ''' state that the UI-thread tail of RenderCurrentStateAsync submits to GL.</summary>
    Private NotInheritable Class RenderPlanResult
        Public RenderData As PreviewResolutionResult
        Public Inst As SkeletonInstance
        Public ShapeToSkel As Dictionary(Of IRenderableShape, SkeletonInstance)
        Public Request As RenderRequest
    End Class

    ''' <summary>CPU compute half of RenderCurrentStateAsync (Finding 2-core): resolves the preview
    ''' variant, builds the merged pose + per-ARMA skeletons, runs the robot-chunk/socket mounting, and
    ''' assembles the RenderRequest. PURE CPU — no WinForms controls, no GL/host.PreviewCtl — so the caller
    ''' runs it on Task.Run, keeping only the GL submission (RenderShapes) + UI gating on the UI thread.
    ''' Returns Nothing if the request was superseded; a result whose RenderData has no shapes signals 'no
    ''' meshes' to the caller (which shows the status + returns).</summary>
    Private Function BuildRenderPlan(previewVariant As PreviewVariantDefinition, host As NpcRenderHost, state As NPCVisualState, requestVersion As Integer) As RenderPlanResult
        Dim _swBrp As System.Diagnostics.Stopwatch = If(Logger.Enabled, System.Diagnostics.Stopwatch.StartNew(), Nothing)
        Dim renderData = _meshCollector.ResolvePreviewVariant(previewVariant)
        Logger.LogLazy(Function() $"[PERF-BRP] ResolvePreviewVariant @ {_swBrp.ElapsedMilliseconds}ms ({renderData?.Shapes?.Count} shapes)")
        If requestVersion <> _previewRequestVersion Then Return Nothing

        If renderData Is Nothing OrElse renderData.Shapes.Count = 0 Then
            Return New RenderPlanResult With {.RenderData = renderData}
        End If

        ' S5 F7i / synth roto r2 (rev-synth-01): the actor's assembly, written once, as soon as the shapes exist - every law of a worn piece
        ' reads it (GameAttachLaw.IsActorPiece): the whole models' mount below (ApplyWholeMount) and, later, every decision the library fixes
        ' when it builds or extracts a mesh. ApplyRenderToggleVisibility, after the load, only moves an entry with the toggles.
        host.EscribirEnsamblajeAntesDeCargar(renderData)

        ' LM body overlays ("tattoos"): resolve the applied preset's Overlays into per-shape
        ' IRenderableShape.OverlayLayers on the SKIN shapes. Runs HERE — on this Task.Run background
        ' thread, after renderData is settled and before the RenderRequest captures renderData.Shapes
        ' (line below: .Shapes = renderData.Shapes) — so the layers travel with the exact shapes that get
        ' rendered. It loads materials via FilesDictionary, the same off-UI-thread material load the base
        ' shapes already did during ResolvePreviewVariant, so it's thread-safe in this context. The method
        ' clears OverlayLayers on every shape when the NPC has no overlays, so switching/clearing an NPC
        ' never leaks a previous NPC's tattoos (and each plan rebuilds fresh shape instances anyway).
        ' este mismo NPC se resuelve para el preview principal (no los dibuja) y para el del editor (sí). Pasar
        ' `_hostProvider()` acá haría que el editor viera lo del principal.
        _morphPoseResolver.ResolveOverlayLayers(state, renderData, host)

        ' Dos checkboxes independientes controlan la pose osea (FMRS) y los morphs de vertice (TRI de chargen).
        ' Los dos se honran en el render completo inicial; los toggles posteriores los manejan sus
        ' CheckedChanged por el flujo granular de MarkDirty, no por un reload completo. El gating fino vive en
        ' BuildCompositeMorphResolver (cara y cuerpo por separado) y no hace falta un AND maestro aca: el
        ' composite devuelve Nothing solo cuando las dos subsecciones estan destildadas.
        ' boneMorphsEnabled alimenta UNICAMENTE la pose FMRS de los huesos de la cara; el escalado por peso
        ' corporal es el toggle aparte bodyWeightEnabled. Con "Show other gender" los deltas FMRS son los del
        ' genero propio del NPC de origen y no corresponden sobre una cabeza del genero destino, asi que se
        ' suprimen (el peso corporal sigue).
        Dim boneMorphsEnabled = host.Toggles.ApplyBoneMorphs AndAlso Not host.PreviewGenderOverride.HasValue
        ' Mismo checkbox, sin el AND del gender-override: bajo Skyrim ese canal gatea los node transforms de
        ' RaceMenu (escala/pos/rot por nodo del cuerpo), que no son gender-específicos como los FMRS.
        Dim nodeXfEnabled = host.Toggles.ApplyBoneMorphs
        ' "FaceGeom en memoria": con el gate ON el collector NO redirigió, así que se dibuja la malla PLANA
        ' y hay que entregarle las posiciones horneadas como geometría base. Nothing con el gate OFF.
        ' ANTES del composite: BuildCompositeMorphResolver lo lee de host.LastHeadBakeService para
        ' filtrar los canales de posición de las shapes gateadas (si no, doble aplicación del chargen).
        Dim headBake = BuildHeadBakeService(state, renderData, host)
        host.LastHeadBakeService = headBake
        Logger.LogLazy(Function() $"[PERF-BRP] headBakeService @ {_swBrp.ElapsedMilliseconds}ms ({If(headBake Is Nothing, 0, headBake.RegisteredCount)} shapes)")
        Dim morphResolver = BuildCompositeMorphResolver(state, renderData, host)
        Logger.LogLazy(Function() $"[PERF-BRP] morphResolver @ {_swBrp.ElapsedMilliseconds}ms")

        ' Build a pose carrying the FMRI/FMRS face bone deltas (each region's bones become
        ' PoseTransformData entries). This pose is applied via SkeletonInstance.ApplyPose which
        ' sets DeltaTransform on each bone — the same mechanism body poses use. The checkbox
        ' toggle lets the user compare "raw face" (no pose, no morphs) vs "with FMRS applied" live.
        Dim bodyWeightEnabled = host.Toggles.ApplyBodyWeight
        Dim sculptEnabled = host.Toggles.ApplySculpt

        ' pre-S7 paso 11 (F1-H4): one skeleton for the whole actor (the head too: paso 11b, user decision of 14-dic); the weight, the NNAM and
        ' the ARMA sculpt are each shape's scale array in the engine's palette (FO4 0x140652550 -> 0x14182E190), not per-ARMA clones.
        Dim inst = PrepareSkeleton(state, renderData)

        ' [PIPBOY-DIAG] dump del skeleton actor para ver si trae el socket donde el Pipboy NIF
        ' espera mounting. Convención vanilla: el host (actor skeleton) expone "P-X" como NiNode,
        ' el cliente (Pipboy NIF) declara "C-X" en BSConnectPoint::Children y el mount-resolver
        ' los matchea. Loguemos cualquier key que contenga "Pip" (case-insensitive) o que arranque
        ' con "P-" (cualquier P- socket). Si no hay nada → no hay punto de mounting → el render
        ' debe inventarlo (anclar a LArm_skin, etc.) o dejar el Pipboy en el origen.
        If Logger.Enabled Then
            Dim skelKeys = inst.SkeletonDictionary.Keys.ToList()
            Dim pipMatches = skelKeys.Where(Function(k) k.Contains("pip", StringComparison.OrdinalIgnoreCase)).OrderBy(Function(k) k).ToList()
            Dim pSocketMatches = skelKeys.Where(Function(k) k.StartsWith("P-", StringComparison.OrdinalIgnoreCase)).OrderBy(Function(k) k).ToList()
            Logger.LogLazy(Function() $"[PIPBOY-DIAG] skeleton total-bones={skelKeys.Count} pip-related-keys=[{String.Join(",", pipMatches)}] P-prefix-keys=[{String.Join(",", pSocketMatches)}]")
        End If

        ' Pipboy synthetic-skin: corre ahora que `inst` está construido. Descubre el bone target
        ' dinámicamente del SkeletonDictionary (case-insensitive match contra "pipboy"). Sin
        ' hardcoding: razas distintas (Ghoul, Child, Synth) pueden traer otro nombre o ninguno.
        _mountingResolver.ApplyPipboySyntheticSkin(renderData, inst)
        ' S5 F2 P2 (L2): every whole model of the actor hung by its Prn, both games (the Pip-Boy keeps its anchor, above).
        _mountingResolver.ApplyWholeMount(renderData, inst)

        Dim basePose = _morphPoseResolver.BuildMergedNpcPose(state, renderData, boneMorphsEnabled, inst, nodeTransformsEnabled:=nodeXfEnabled)
        ' Bone-morphs → capa MorphDeltaTransform (deja libre la capa pose/animación).
        inst.ApplyBoneMorphPose(basePose)

        Logger.LogLazy(Function() $"[PERF-BRP] initial PrepareSkeleton+BuildMergedNpcPose @ {_swBrp.ElapsedMilliseconds}ms")

        ' The skeleton each shape is drawn with: the actor's, for every shape. pre-S7 paso 11b (rv-12; decision of the user of 14-dic, after the
        ' sheet with and without the head's own skeleton gave 0 px in 10 frames, out\paso11\hojas\hoja_11b_*.png): no separate head skeleton
        ' (headInst / LastHeadSkeletonInstance are gone) - the head parts take the weight by their scale array and never the NNAM (0x140661870
        ' passes it null; BipedScaleTargets: Pieza -1). F1-H4: no per-ARMA clone either - the weight, the NNAM and the sculpt of each shape are
        ' its scale array in the engine's palette (PonerArreglosDeEscala), which no child inherits.
        Dim shapeToSkel As New Dictionary(Of IRenderableShape, SkeletonInstance)
        For Each shape In renderData.Shapes
            shapeToSkel(shape) = inst
        Next
        _morphPoseResolver.PonerArreglosDeEscala(state, renderData.PiezasDelBiped, FormasConPieza(renderData), bodyWeightEnabled, sculptEnabled)
        Logger.LogLazy(Function() $"[PERF-BRP] scale arrays @ {_swBrp.ElapsedMilliseconds}ms")

        ' Per-shape meatcap classification by geometry: read BSSubIndexTriShape segmentation,
        ' classify each shape via ClassifyShapeMeatcap (Confirmed = NIF enum SECTIONCAP/TORSOCAP,
        ' Tentative = BS-OS-only "Gore" range 100/102/103). Complementary to the candidate-based
        ' marking in ApplyShapeGeometry which sets ShapeMeatcap=Confirmed for HDPT type=7.
        ' This loop only writes when classification != Normal so the candidate-side mark for
        ' headpart meatcaps is preserved if the geometry doesn't also flag itself.
        ' Per-shape Try/Catch: one shape with bad geometry must NOT abort classification for the
        ' rest (a single throw used to silently skip every remaining shape). Isolate per shape and
        ' log the offender so the bad geometry is diagnosable instead of swallowed.
        For Each sh In renderData.Shapes
            Try
                Dim cls = ShapeMeatcapClassifier.ClassifyShapeMeatcap(sh.Geometry)
                If cls <> MeatcapClassification.Normal Then
                    renderData.ShapeMeatcap(sh) = cls
                End If
            Catch ex As Exception
                Dim shapeNameCopy = sh.ShapeName
                Logger.LogLazy(Function() $"[MEATCAP-CLASSIFY] shape='{shapeNameCopy}' classification failed (skipped): {ex.GetType().Name}: {ex.Message}")
            End Try
        Next

        Dim skelResolver As ISkeletonResolver = New MultiInstanceSkeletonResolver(shapeToSkel, inst)

        ' pre-S7 F1-H0 / paso 4 (propuesta_pre_s7.md §2.10.1; user decisions of 7-dec-2026): the Object Template's pieces - the NPC's and its
        ' worn ARMO's - hang by the actor's tree as the engine builds it (ConnectPointTreeLaw): bones, rest worlds in the Mount plan, No Anim
        ' Sync, skins and anchors; a piece the engine does not hang is not drawn, with its notice. Then the Mount layer, base skeleton first
        ' and each per-ARMA clone with its own subset (TargetSkel) - the same ApplyMountPlanForActor the pose-dirty refresh calls.
        _mountingResolver.ColgarPorElArbolDelActor(inst, renderData, state)
        _mountingResolver.ApplyMountPlanForActor(inst, renderData)

        Dim shapesPreCount = renderData.Shapes.Count
        Logger.LogLazy(Function() $"[RENDER-DISPATCH] shapes={shapesPreCount} (pre-render)")
        For Each sh In renderData.Shapes
            ' The per-shape RENDER-DISPATCH dump below is pure diagnostics, but it eagerly builds
            ' ~16 material/texture .ToString() strings per shape BEFORE the lazy log. Skip it
            ' entirely when logging is off so a normal render doesn't pay it on the UI thread.
            If Not Logger.Enabled Then Continue For
            Dim shapeName = sh.ShapeName
            Dim hide = sh.RenderHide
            Logger.LogLazy(Function() $"[RENDER-DISPATCH-SHAPE] '{shapeName}' hide={hide}")

            Dim sm = sh.ShapeMaterial
            Dim mPath As String = "<no-mat>"
            Dim mAT As String = "?"
            Dim mATRef As String = "?"
            Dim mABM As String = "?"
            Dim mDiff As String = ""
            Dim mShader As String = "?"
            Dim mFacegen As String = "?"
            Dim mSkinTint As String = "?"
            Dim mHair As String = "?"
            Dim mDecal As String = "?"
            Dim mTwoSided As String = "?"
            Dim mAlphaBlendFlag As String = "?"
            Dim mTintR As String = "?"
            Dim mTintG As String = "?"
            Dim mTintB As String = "?"
            If sm IsNot Nothing Then
                mPath = If(sm.path, "")
                If sm.material IsNot Nothing Then
                    mAT = sm.material.AlphaTest.ToString()
                    mATRef = sm.material.AlphaTestRef.ToString()
                    mABM = sm.material.AlphaBlendMode.ToString()
                    mDiff = If(sm.material.Diffuse_or_Base_Texture, "")
                    mShader = sm.material.NifShaderType.ToString()
                    mFacegen = sm.material.Facegen.ToString()
                    mSkinTint = sm.material.SkinTint.ToString()
                    mHair = sm.material.Hair.ToString()
                    mDecal = sm.material.Decal.ToString()
                    mTwoSided = sm.material.TwoSided.ToString()
                    ' Render shader reads SkinTintColor (alias of BGSM HairTintColor) if SkinTint=True,
                    ' else HairTintColor if Hair=True. Both back the same BGSM byte.
                    Dim activeTint = If(sm.material.SkinTint, sm.material.SkinTintColor, sm.material.HairTintColor)
                    mTintR = activeTint.R.ToString()
                    mTintG = activeTint.G.ToString()
                    mTintB = activeTint.B.ToString()
                End If
            End If
            Dim hasVC As String = "?"
            Dim hasVA As String = "?"
            If sh.Geometry IsNot Nothing Then
                hasVC = sh.Geometry.HasVertexColors.ToString()
            End If
            If sh.NifShader IsNot Nothing Then
                hasVA = sh.NifShader.HasVertexAlpha.ToString()
            End If
            Dim showVC = sh.ShowVertexColor.ToString()
            Dim mPathLog = mPath
            Dim mAtLog = mAT
            Dim mAtRefLog = mATRef
            Dim mAbmLog = mABM
            Dim mDiffLog = mDiff
            Dim mShaderLog = mShader
            Dim mFacegenLog = mFacegen
            Dim mSkinTintLog = mSkinTint
            Dim mHairLog = mHair
            Dim mDecalLog = mDecal
            Dim mTwoSidedLog = mTwoSided
            Dim mTintRLog = mTintR
            Dim mTintGLog = mTintG
            Dim mTintBLog = mTintB
            Dim hasVcLog = hasVC
            Dim hasVaLog = hasVA
            Dim showVcLog = showVC
            Dim shapeNameDispatch = shapeName
            Logger.LogLazy(Function() $"[RENDER-DISPATCH-MAT] '{shapeNameDispatch}' path='{mPathLog}' AT={mAtLog} ATRef={mAtRefLog} ABM={mAbmLog} shader={mShaderLog} facegen={mFacegenLog} skinTint={mSkinTintLog} hair={mHairLog} decal={mDecalLog} twoSided={mTwoSidedLog} tintRGB=({mTintRLog},{mTintGLog},{mTintBLog})")
            Logger.LogLazy(Function() $"[RENDER-DISPATCH-TEX] '{shapeNameDispatch}' diffuse='{mDiffLog}' hasVC={hasVcLog} hasVA={hasVaLog} showVC={showVcLog}")
        Next

        Logger.LogLazy(Function() $"[PERF-BRP] meatcap + actor's tree @ {_swBrp.ElapsedMilliseconds}ms")
        Dim request As New RenderRequest With {
            .Shapes = renderData.Shapes,
            .SourceNifs = renderData.SourceNifs,
            .SkeletonResolver = skelResolver,
            .MorphResolver = morphResolver,
            .BaseGeometryProvider = headBake,
            .RecalculateNormals = Config_App.Current.Setting_RecalculateNormals,
            .ResetCamera = True
        }
        Logger.LogLazy(Function() $"[PERF-BRP] ===== BuildRenderPlan TOTAL = {_swBrp.ElapsedMilliseconds}ms =====")
        Return New RenderPlanResult With {.RenderData = renderData, .Inst = inst, .ShapeToSkel = shapeToSkel, .Request = request}
    End Function

    ''' <summary>Enable/disable the render-toggle checkboxes. Called around the background render compute
    ''' (BuildRenderPlan on Task.Run): disabling them while the compute runs prevents a CheckedChanged
    ''' handler from reassigning <c>_renderHost.Toggles</c> mid-compute, which would otherwise let
    ''' BuildRenderPlan + the morph resolvers read an inconsistent toggle snapshot off the UI thread.
    ''' Only the toggles are frozen; the NPC tree / outfit combo stay live (their selection is captured
    ''' into the request BEFORE the await, and overlapping renders are serialized by _renderGate).</summary>
    Private Sub SetRenderTogglesEnabled(enabled As Boolean)
        CheckBoxApplyBoneMorphs.Enabled = enabled
        CheckBoxApplyVertexMorphs.Enabled = enabled
        CheckBoxApplyBodyWeight.Enabled = enabled
        CheckBoxApplySculpt.Enabled = enabled
        CheckBoxBodyTri.Enabled = enabled
        CheckBoxRenderArmor.Enabled = enabled
        CheckBoxRenderUnderarmor.Enabled = enabled
        CheckBoxRenderBody.Enabled = enabled
        CheckBoxRenderHeadwear.Enabled = enabled
        ' Gore: en Skyrim queda deshabilitado SIEMPRE (no hay meatcaps que ocultar), así que el re-enable
        ' post-render no puede resucitarlo. El valor persistido se conserva igual.
        CheckBoxRenderGore.Enabled = enabled AndAlso RenderToggleLabels.GoreEnabledForGame()
    End Sub

    ''' <summary>Rótulos + tooltips game-aware de los 10 checkboxes de la toolbar de preview, y deshabilitado
    ''' del gore bajo Skyrim. Se llama en Load (el juego ya viene pineado del Preflight).</summary>
    Private Sub ApplyRenderToggleLabelsForGame()
        RenderToggleLabels.Apply(CheckBoxApplyBoneMorphs, CheckBoxApplyVertexMorphs, CheckBoxApplyBodyWeight,
                                 CheckBoxApplySculpt, CheckBoxBodyTri,
                                 CheckBoxRenderBody, CheckBoxRenderUnderarmor, CheckBoxRenderArmor,
                                 CheckBoxRenderHeadwear, CheckBoxRenderGore)
        ' El grupo Load/Save de presets es LooksMenu (F4SE) en FO4 y RaceMenu (SKSE) en Skyrim.
        LabelLooksMenu.Text = If(RenderToggleLabels.IsSse(), "RaceMenu:", "LooksMenu:")
    End Sub

    ''' <summary>Last step of a render — invoked by the post-texture-upload hook AFTER face tint
    ''' bake passes have completed and the shapes have been revealed. Resets the camera RESPECTING
    ''' the Settings_Camara flags (FreezeCamera/ResetZoom/ResetAngles — same as WM/the render pipeline
    ''' on selection; no Force) now that mesh bounds reflect the final visible pose, then triggers a
    ''' repaint. Deferred into the hook so it sees populated mesh bounds rather than the pre-reveal state.</summary>
    Private Sub FinalizeRenderCamera(host As NpcRenderHost)
        If host Is Nothing OrElse host.PreviewCtl Is Nothing Then Return
        Try
            host.PreviewCtl.ResetCamera()
            host.PreviewCtl.UpdateRequired = True
            host.PreviewCtl.RefreshRender()
        Catch ex As Exception
        End Try
    End Sub

    ''' <summary>Render the given NPC into the supplied host's preview. Used by editor forms
    ''' to drive their embedded PreviewControl independently of the main form's preview.
    ''' The targetHost must already have its Toggles and AppliedPresets configured before
    ''' this call (typically Toggles via OnlyFace/FullBody preset and AppliedPresets shared
    ''' by reference with the MainForm so live overlay edits inside the modal write through
    ''' to the same dict the MainForm will re-resolve from on close).
    ''' Friend (not Public) because <see cref="NpcRenderHost"/> is itself Friend; promoting this to
    ''' Public would leak the type out of the assembly.</summary>
    Friend Async Function RenderInHostAsync(targetHost As NpcRenderHost, npcFormID As UInteger) As Task
        ArgumentNullException.ThrowIfNull(targetHost)
        Dim npc As NPC_Data = Nothing
        If Not _ctx.NpcCache.TryGetValue(npcFormID, npc) OrElse npc Is Nothing Then
            Throw New InvalidOperationException($"NPC 0x{npcFormID:X8} not in cache.")
        End If
        Dim requestVersion = Threading.Interlocked.Increment(_previewRequestVersion)
        Await LoadNPCOnDemandAsyncFromExisting(npc, requestVersion, targetHost)
    End Function

    ''' <summary>Clear the blanket RenderHide=True set during the load+tint window, then apply
    ''' the diagnostic toggles on top. Idempotent — safe to call repeatedly.</summary>
    Private Sub RevealAllShapes(Optional host As NpcRenderHost = Nothing)
        If host Is Nothing Then host = _renderHost
        If host.LastRenderData Is Nothing OrElse host.LastRenderData.Shapes Is Nothing Then Return
        For Each sh In host.LastRenderData.Shapes
            sh.RenderHide = False
        Next
        host.ApplyRenderToggleVisibility()  ' Includes RefreshRender at the end.
    End Sub

    ''' <summary>Facade for the editors: delegates to the FaceTint resolver's live tint refresh
    ''' (rollback to pristine → re-compose face tints + skin SoftLight → refresh uniforms). Kept on
    ''' MainForm so EditFace_Form's <c>_mainForm.RefreshFaceTintLivePreview</c> call site stays
    ''' unchanged.</summary>
    Friend Function RefreshFaceTintLivePreview(Optional host As NpcRenderHost = Nothing) As Boolean
        If Not _faceTintResolver.RefreshFaceTintLivePreview(host) Then Return False
        RefreshOverlayLayersAfterSkinTone(If(host, _renderHost))
        Return True
    End Function

    ''' <summary>Ola 7h round 4c: a live edit rewrote the NPC's effective QNAM (state.TextureLightingColor) - F4EE's npc-&gt;skinColor, the
    ''' tint an overlay layer whose material is SkinTint takes when the overlay has none (OverlayInterface.cpp:207-213), and which an NPC
    ''' keeps (the engine's actor-tone walk runs at the load only for the player, D:\WinTmp\rc\re25\re.md 3 and addenda). The layers are
    ''' rebuilt by their one producer (RefreshOverlayLayersLive -&gt; NpcMorphPoseResolver.ResolveOverlayLayers -&gt;
    ''' OverlayMaterialLayer.FromF4ee); nothing to do on a host without layers.</summary>
    Private Sub RefreshOverlayLayersAfterSkinTone(host As NpcRenderHost)
        If host Is Nothing Then Exit Sub
        Dim conCapas As Boolean
        SyncLock host.OverlayCapasPorEntrada
            conCapas = host.OverlayCapasPorEntrada.Count > 0
        End SyncLock
        If conCapas Then RefreshOverlayLayersLive(host)
    End Sub

    ''' <summary>Facade del editor de cuerpo: repinta SOLO el tono de piel del cuerpo con el ajuste manual
    ''' (re-resuelve el QNAM efectivo y reescribe los uniforms del soft-light). No recompone la cara ni toca
    ''' texturas -- el ajuste no entra por ahi-, asi que sirve para arrastrar un slider y para las iteraciones
    ''' del auto-calc.</summary>
    Friend Function RefreshBodySkinToneLive(offset As SkinToneQnamOffset, Optional host As NpcRenderHost = Nothing) As Boolean
        If Not _faceTintResolver.RefreshBodySkinToneLive(offset, host) Then Return False
        RefreshOverlayLayersAfterSkinTone(If(host, _renderHost))
        Return True
    End Function

    ''' <summary>Tono de piel BASE del host (sin el ajuste manual). Nothing = este NPC no tiene tono derivable
    ''' -- la misma condicion con la que el render se saltea el soft-light del cuerpo-, y es lo que el editor
    ''' usa para deshabilitar el tab en vez de ofrecer sliders inertes.</summary>
    Friend Function ResolveBaseSkinToneForHost(host As NpcRenderHost) As Nullable(Of Color)
        If host Is Nothing OrElse host.LastRenderedState Is Nothing Then Return Nothing
        Return _materialResolver.ResolveNpcSkinToneColor(host.LastRenderedState)
    End Function

    ''' <summary>Tono de piel EFECTIVO del cuerpo (base + ajuste manual) = exactamente el QNAM que se va a
    ''' escribir en el ESP y a hornear. Solo para mostrarlo en el editor.</summary>
    Friend Function ResolveBodySkinToneForHost(host As NpcRenderHost) As Nullable(Of Color)
        If host Is Nothing OrElse host.LastRenderedState Is Nothing Then Return Nothing
        Return _materialResolver.ResolveNpcBodySkinToneColor(host.LastRenderedState)
    End Function

    ''' <summary>True cuando el NPC del host es de Skyrim SE y su raza no tiene capa de tono (TINP 6): el CK SSE le da el tinte neutro
    ''' (128,128,128) (0x14190EF5D) y el ajuste del editor se aplica sobre ese neutro, ley de la app (decision gd12-07, gd-12
    ''' §10.2.6). El panel Skin Tint lo usa para avisarlo.</summary>
    Friend Function RazaSinCapaDeTonoSse(host As NpcRenderHost) As Boolean
        If host Is Nothing OrElse host.LastRenderedState Is Nothing Then Return False
        If Config_App.Current Is Nothing OrElse Config_App.Current.Game <> Config_App.Game_Enum.Skyrim Then Return False
        Dim st = host.LastRenderedState
        Dim rr = _pluginManager.GetRecord(st.RaceFormID)
        If rr Is Nothing OrElse rr.Header.Signature <> "RACE" Then Return False
        Return Not SseFaceTintComposer.RaceHasSkinToneLayer(_pluginManager, st.RaceFormID, st.IsFemale)
    End Function

    ''' <summary>Facade for the editors: delegates to the skin-override live-preview fast-path. Kept on
    ''' MainForm so EditBody_Form's <c>_mainForm.RefreshBodySkinLivePreview</c> call site stays
    ''' unchanged.</summary>
    Friend Function RefreshBodySkinLivePreview(Optional host As NpcRenderHost = Nothing) As Boolean
        Return _skinLivePreview.RefreshBodySkinLivePreview(host)
    End Function

    ''' <summary>Re-resuelve las capas de overlay sobre el render data EXISTENTE del host (re-hornea el nuevo
    ''' UV/tint en los materiales de capa) y repinta, SIN un BuildRenderPlan completo: sin re-colectar mallas ni
    ''' recargar el NIF. Es para ediciones de propiedades de overlay (offset/escala/tint). False si el host
    ''' todavia no tiene render data, y el caller cae al reload completo.
    ''' <para>Es seguro para offset/escala/tint porque el conjunto de overlays y sus materiales de slot no
    ''' cambian: solo cambian los parametros del material de capa. Esas texturas ya estan en el diccionario de
    ''' la GPU desde el render inicial y la libreria bindea los overlays por path al dibujar, asi que un repaint
    ''' muestra los parametros nuevos sin recargar texturas ni reconstruir mallas.</para></summary>
    Friend Function RefreshOverlayLayersLive(host As NpcRenderHost) As Boolean
        If host Is Nothing OrElse host.LastRenderedState Is Nothing OrElse host.LastRenderData Is Nothing Then Return False
        ' EL HOST VA EXPLÍCITO, IGUAL QUE EN BuildRenderPlan. Omitirlo caía al `_hostProvider()` = el host
        ' overlays del pool magic: se veían al abrir (reload completo, que sí pasa el host) y desaparecían al
        ' primer arrastre del slider de Opacity, sin volver hasta el próximo reload completo. Es exactamente el
        ' modo de falla contra el que existe el parámetro.
        _morphPoseResolver.ResolveOverlayLayers(host.LastRenderedState, host.LastRenderData, host)
        If host.PreviewCtl IsNot Nothing Then host.PreviewCtl.InvalidateRender()
        Return True
    End Function













    ' Naming helpers moved to FaceTintInputBuilder. Wrappers preserve the existing
    ' private signatures used by other MainForm members (TintPickerDialog, EditFace_Form,
    ' diagnostic logs, etc).
    Private Shared Function TintSlotName(slot As UShort) As String
        Return FaceTintInputBuilder.TintSlotName(slot)
    End Function

    Private Shared Function BlendOpName(op As UInteger) As String
        Return FaceTintInputBuilder.BlendOpName(op)
    End Function

    Private Shared Function FormatTintFlagsName(flags As UShort) As String
        Return FaceTintInputBuilder.FormatTintFlagsName(flags)
    End Function

    Private Shared Function NormalizeDictionaryKeyWithTexturesPrefix(rawPath As String) As String
        Return FaceTintInputBuilder.NormalizeDictionaryKeyWithTexturesPrefix(rawPath)
    End Function



    ''' <summary>Build the outfit combo entries for the current base state: up to two entries
    ''' (Default + Sleep), each holding one sampled realization of ARMO FormIDs. Reroll re-samples
    ''' a single entry via <see cref="OutfitResolver.SampleOutfitWithKeywords"/>.</summary>
    Private Function BuildOutfitComboEntries(state As NPCVisualState) As List(Of OutfitComboEntry)
        Dim entries As New List(Of OutfitComboEntry)
        If state Is Nothing Then Return entries

        ' ⛔ UNA ENTRADA QUE TIRA NO SE LLEVA EL RENDER ENTERO. Esto corre adentro de `Task.Run` y aguas
        ' abajo hay throws deliberados —la lista por nivel SIN SELLAR, el Tag con otro contrato—: sin
        ' esto, un borrador en mal estado dejaba al NPC sin dibujar, no sin ese atuendo. Se saltea ESA
        ' entrada, con la causa en el log; nunca se traga mudo.
        For Each r In RanurasDeAtuendo(state)
            AgregarEntradaDeAtuendo(entries, r.Otft, r.Kind, r.Nombre)
        Next

        Return entries
    End Function

    ''' <summary>The outfit slots of a state, in the order of the combo's entries: Default (DOFT), then Sleep (SOFT). The one list
    ''' <see cref="BuildOutfitComboEntries"/> and <see cref="AtuendoDelGesto"/> walk.</summary>
    Private Shared Function RanurasDeAtuendo(state As NPCVisualState) As (Otft As UInteger, Kind As OutfitSlotKind, Nombre As String)()
        Return {(state.DefaultOutfitFormID, OutfitSlotKind.DefaultOutfit, "Default"),
                (state.SleepOutfitFormID, OutfitSlotKind.SleepOutfit, "Sleep")}
    End Function

    ''' <summary>pre-S7 paso 6 §3t: THE ONE SEDE of the outfit a gesture installs, for both loads (<see cref="LoadNPCOnDemandAsync"/>,
    ''' <see cref="LoadNPCOnDemandAsyncFromExisting"/>). User decisions of 10-dic (pre_s7\decisiones_usuario.md:148, «Conservar el atuendo»,
    ''' and :149, «Sí, también esos tres»): a gesture that is not the random button - every caller of LoadNPCOnDemandAsyncFromExisting, the
    ''' click in section 1 on the same NPC, choosing it in the tree and the OK of CharGen Options - keeps the outfit of lists that is on screen
    ''' while the NPC's outfit is the same; another NPC is drawn as always; only the random button draws it again (its
    ''' <paramref name="mostrado"/> is Nothing, <see cref="AtuendoEnPantallaDelGesto"/>). Conduct of the app decided by the user (the engine
    ''' has no such gesture): before it, these paths drew the outfit again (BuildOutfitComboEntries) and forgot the backup realization, in S6
    ''' too (avance §3s, the trace of synth13_ancla).
    ''' <para>Slot by slot (Default = DOFT, Sleep = SOFT; <see cref="RanurasDeAtuendo"/>): the entry on screen of the same slot and the
    ''' same OTFT is KEPT (a copy) when neither it nor the outfit now is a draft; otherwise that slot is built as today (a record's OTFT
    ''' drawn by OutfitResolver; a draft rebuilt from the draft, which does not draw: <see cref="OutfitComboEntry.DelBorrador"/>).
    ''' Nothing on screen for this NPC (<paramref name="mostrado"/> Nothing) = every slot built, as today.</para>
    ''' <para>Reconstruidas: some slot was built or dropped - the caller forgets the backup realization then, and only then (the
    ''' backup lives what a set of entries lives, <see cref="_respaldoDeRealizacion"/>). Indice: the entry to select in the main view's
    ''' combo - the one selected on screen when its slot was kept, else 0 (as <see cref="PopulateOutfitCombo"/> did always).</para>
    ''' <para>Runs inside Task.Run: it reads only <paramref name="mostrado"/> (a copy taken on the UI thread) and the drafts' snapshot
    ''' (<see cref="OutfitDraftParaRender"/>).</para></summary>
    Private Function AtuendoDelGesto(state As NPCVisualState, mostrado As AtuendoEnPantalla) _
            As (Entradas As List(Of OutfitComboEntry), Reconstruidas As Boolean, Indice As Integer)
#If DEBUG Then
        ' mutant gesto-resortea-atuendo (§3t, EstadoAbGate --selector [atuendo-gesto]): the conduct before the user's decision of 10-dic -
        ' the gesture draws the outfit again and forgets the backup
        If NpcGateMutant.Activo("gesto-resortea-atuendo") Then Return (BuildOutfitComboEntries(state), True, 0)
#End If
        If state Is Nothing OrElse mostrado Is Nothing Then Return (BuildOutfitComboEntries(state), True, 0)
        Dim entries As New List(Of OutfitComboEntry)
        Dim construidas = 0
        Dim seleccionada = If(mostrado.Indice >= 0 AndAlso mostrado.Indice < mostrado.Entradas.Count, mostrado.Entradas(mostrado.Indice), Nothing)
        Dim indice = 0
        For Each r In RanurasDeAtuendo(state)
            Dim enPantalla = mostrado.Entradas.FirstOrDefault(Function(e) e.SlotKind = r.Kind)
            Dim seConserva = r.Otft <> 0UI AndAlso enPantalla IsNot Nothing AndAlso enPantalla.OutfitFormID = r.Otft AndAlso
                             Not enPantalla.DelBorrador AndAlso OutfitDraftParaRender(r.Otft) Is Nothing
            ' rev6-39 (P36-2 (a), decisiones_usuario.md:151: «Re-sortear con aviso», as rv-87): the kept realization must be one the outfit
            ' can give at the session's List level (OutfitResolver.PuedeSalir, the law's recognizer); if not, the slot is drawn again.
            ' rev6-48 (revisor implementacion_paso6_r1.md:295) and rev6-52 (:306-311): asked only when the List level differs from the
            ' entry's (OutfitComboEntry.Nivel) or a record may have changed since the entry was drawn or last asked (OutfitComboEntry.Version
            ' against PluginManager.VersionDeRegistros, which every writer of the record store raises). The kept entry's realization reads
            ' only records (AddOutfitEntryIfPresent passes no leveledResolver) and an entry of an outfit draft is never kept (seConserva
            ' above); but records DO change in the same PluginManager while the session lives: the Save read-back mounts what was saved
            ' (ApplyPostSaveReadback -> PluginManager.MergeOverridePlugin) and RevertAppOverrideInMemory restores the mod's record - so the
            ' version, not the load order, says whether a list of its path may be another.
            Dim nivel = NpcStateResolver.NivelDeLaSesion
            Dim version = _pluginManager.VersionDeRegistros   ' rev6-52: read BEFORE PuedeSalir reads the records
            Dim preguntar = seConserva AndAlso (enPantalla.Nivel <> nivel OrElse enPantalla.Version <> version)
#If DEBUG Then
            ' mutant puede-salir-siempre (EstadoAbGate --selector [atuendo-nivel]): the conduct before rev6-48 - every kept slot asks
            If seConserva AndAlso NpcGateMutant.Activo("puede-salir-siempre") Then preguntar = True
            If preguntar Then Threading.Interlocked.Increment(NpcGateMutant.LlamadasAPuedeSalir)
#End If
            If preguntar AndAlso Not OutfitResolver.PuedeSalir(r.Otft, enPantalla.SampledArmorFormIDs, enPantalla.SampledArmorCaminos, _pluginManager, nivel) Then
                seConserva = False
                Dim recO = _pluginManager.GetRecord(r.Otft)
                state.Avisos.Add($"{If(recO IsNot Nothing AndAlso recO.EditorID <> "", recO.EditorID, r.Otft.ToString("X8"))}: outfit cannot come out at list level {nivel}; re-rolled.")
            End If
            If seConserva Then
                If enPantalla Is seleccionada Then indice = entries.Count
                Dim conservada = enPantalla.Copia()
                conservada.Nivel = nivel                                         ' rev6-48: it can come out at this level (asked, or the same)
                conservada.Version = version                                     ' rev6-52: ... over the records of this version
                entries.Add(conservada)
            Else
                Dim antes = entries.Count
                AgregarEntradaDeAtuendo(entries, r.Otft, r.Kind, r.Nombre)
                If entries.Count <> antes OrElse enPantalla IsNot Nothing Then construidas += 1
            End If
        Next
        Return (entries, construidas > 0, indice)
    End Function

    ''' <summary>«Hornear lo que se veia al editar» (propuesta_edicion_variante.md 2.6.1, hl-10): THE ONE FUNCTION that decides the anchor and the
    ''' outfit each of the three loads resolves <paramref name="raiz"/> with. A pending NPC with an anchor appears as it was edited, whatever the
    ''' way in (decisions of the user of 20-dic: R5 «La variante con que la edite», section 2 «La que edite», hl-12 «Respetar lo que edite»): its
    ''' anchor as it is, with its context, and its outfit. Otherwise each load as before: the random button draws; a choice in the bar or the
    ''' state on screen anchors (a repaint); the click in section 1 is the NPC alone (DelClicEnLaSeccion1, decision of 9-dic); section 2 draws.
    ''' Read on the UI thread, before the load's Task.Run (as EstadoMostrado and AtuendoMostrado always were). Anclada = the anchor was used.</summary>
    Private Function AnclaDeLaCarga(raiz As UInteger, host As NpcRenderHost, carga As TipoDeCarga,
                                    Optional pinElegido As NpcStateResolver.LeveledLeafPin = Nothing) _
            As (Pin As NpcStateResolver.LeveledLeafPin, Atuendo As AtuendoEnPantalla, Anclada As Boolean)
        If carga = TipoDeCarga.Seccion1Azar Then Return (NpcStateResolver.LeveledLeafPin.Reroll, Nothing, False)
        If carga = TipoDeCarga.DesdeExistente Then
            If pinElegido IsNot Nothing Then Return (pinElegido, AtuendoEnPantallaDelGesto(raiz, host, esAzar:=False), False)
            Dim mostrado = EstadoMostrado(raiz, host)
            If mostrado IsNot Nothing Then Return (NpcStateResolver.LeveledLeafPin.DelEstado(mostrado), AtuendoEnPantallaDelGesto(raiz, host, esAzar:=False), False)
        End If
        Dim v = AnclaDe(raiz)
#If DEBUG Then
        ' mutant vuelta-sin-ancla (EstadoAbGate --variant-guardar R5): the load does not apply the anchor
        If NpcGateMutant.Activo("vuelta-sin-ancla") Then v = Nothing
        ' mutant seccion2-ignora-ancla (R5 desde la seccion 2): the list's load does not ask for the anchor
        If carga = TipoDeCarga.Seccion2 AndAlso NpcGateMutant.Activo("seccion2-ignora-ancla") Then v = Nothing
#End If
        If v IsNot Nothing Then
            Dim pin = v.Pin
            Dim atuendo = v.Atuendo
#If DEBUG Then
            ' mutant vuelta-seccion1-sin-contexto (R5 edited from section 2): section 1 takes the gesture's context out of a pending NPC's anchor
            If carga = TipoDeCarga.Seccion1 AndAlso NpcGateMutant.Activo("vuelta-seccion1-sin-contexto") AndAlso pin.ContextoDelGestoDeLista Then
                pin = New NpcStateResolver.LeveledLeafPin(pin.OtEleccion, pin.EleccionesDeRopa.ToDictionary(Function(kv) kv.Key, Function(kv) kv.Value),
                                                          pin.HojasPorRanura.ToDictionary(Function(kv) kv.Key, Function(kv) kv.Value), Nothing,
                                                          pin.Legendaria, pin.NivelDeLista, pin.ContextoLlkcDeRopa.ToDictionary(Function(kv) kv.Key, Function(kv) kv.Value),
                                                          ranurasAMano:=pin.RanurasAMano)
            End If
            ' mutant vuelta-sin-atuendo-anclado (R5 con la ropa): the load does not pass the anchor's outfit
            If NpcGateMutant.Activo("vuelta-sin-atuendo-anclado") Then atuendo = Nothing
            ' mutant nivel-salta-al-ancla (R5 con el List level cambiado): the session's List level jumps to the anchor's (decision: it does not)
            If NpcGateMutant.Activo("nivel-salta-al-ancla") AndAlso pin.NivelDeLista > 0 Then NpcStateResolver.NivelDeLaSesion = pin.NivelDeLista
#End If
            Return (pin, atuendo, True)
        End If
        Select Case carga
            Case TipoDeCarga.Seccion1
                Return (NpcStateResolver.LeveledLeafPin.DelClicEnLaSeccion1(EstadoMostrado(raiz, host)), AtuendoEnPantallaDelGesto(raiz, host, esAzar:=False), False)
            Case TipoDeCarga.Seccion2
                Return (NpcStateResolver.LeveledLeafPin.Reroll, Nothing, False)
            Case Else
                Return (NpcStateResolver.LeveledLeafPin.DelEstado(Nothing), AtuendoEnPantallaDelGesto(raiz, host, esAzar:=False), False)
        End Select
    End Function

    ''' <summary>The resolution of a load (inside its Task.Run): the NPC by the resolver with the anchor <see cref="AnclaDeLaCarga"/> decided, and
    ''' its outfit by the one sede (<see cref="AtuendoDelGesto"/>, with the outfit that load keeps). The section-2 gesture's context only for a
    ''' draw: an anchored NPC keeps the context of its anchor (hl-10), and the gesture's notices go with it.</summary>
    Private Function ResolverLaCarga(npc As NPC_Data, host As NpcRenderHost,
                                     carga As (Pin As NpcStateResolver.LeveledLeafPin, Atuendo As AtuendoEnPantalla, Anclada As Boolean),
                                     gesto As NpcStateResolver.GestoDeLista) _
            As (Estado As NPCVisualState, Atuendo As (Entradas As List(Of OutfitComboEntry), Reconstruidas As Boolean, Indice As Integer))
        Dim st = _stateResolver.ResolveNPCBaseState(npc, host, carga.Pin, If(carga.Anclada, Nothing, gesto))
        If carga.Anclada AndAlso gesto IsNot Nothing AndAlso st IsNot Nothing Then
            For Each av In gesto.Avisos
                If Not st.Avisos.Contains(av) Then st.Avisos.Add(av)
            Next
        End If
        Return (st, AtuendoDelGesto(st, carga.Atuendo))
    End Function

    ''' <summary>pre-S7 paso 6 §3t: the outfit <paramref name="host"/> (or, as <see cref="EstadoMostrado"/> falls back, the main view) has
    ''' on screen for <paramref name="rootNpcFormID"/> - read on the UI thread, a copy of its entries; Nothing when no host shows that NPC
    ''' or its entries are another NPC's (CurrentBaseState and the entries are installed together, before the render publishes
    ''' LastRenderedState).</summary>
    Private Function AtuendoMostrado(rootNpcFormID As UInteger, host As NpcRenderHost) As AtuendoEnPantalla
        Dim h = HostQueMuestra(rootNpcFormID, host)
        If h Is Nothing OrElse h.CurrentBaseState Is Nothing OrElse h.CurrentBaseState.RootNpcFormID <> rootNpcFormID Then Return Nothing
        If h Is _renderHost Then
            Dim idx = If(ComboBoxOutfit.InvokeRequired,
                         CInt(ComboBoxOutfit.Invoke(Function() ComboBoxOutfit.SelectedIndex)),
                         ComboBoxOutfit.SelectedIndex)
            Return New AtuendoEnPantalla(_currentOutfitEntries.ToList(), idx)
        End If
        If h.OutfitEntries Is Nothing Then Return Nothing
        Return New AtuendoEnPantalla(h.OutfitEntries.ToList(), 0)
    End Function

    ''' <summary>§3t: what a gesture keeps of the outfit on screen - Nothing for the random button (<paramref name="esAzar"/>: it draws
    ''' again, user decisions of 10-dic, pre_s7\decisiones_usuario.md:148-149), else <see cref="AtuendoMostrado"/>. The one place both
    ''' loads (<see cref="LoadNPCOnDemandAsync"/>, <see cref="LoadNPCOnDemandAsyncFromExisting"/>) and the harness's seam ask.</summary>
    Private Function AtuendoEnPantallaDelGesto(rootNpcFormID As UInteger, host As NpcRenderHost, esAzar As Boolean) As AtuendoEnPantalla
        If esAzar Then Return Nothing
        Return AtuendoMostrado(rootNpcFormID, host)
    End Function

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (§3t, EstadoAbGate --selector [atuendo-gesto]): the outfit of a gesture on the main view, by the SAME
    ''' functions both loads call (what the gesture keeps on screen, then the gesture's outfit). <paramref name="esAzar"/> = the random
    ''' button (LoadNPCOnDemandAsync with rerollLeveled); False = every gesture that is not a draw (the click in section 1, its re-render,
    ''' every caller of LoadNPCOnDemandAsyncFromExisting).</summary>
    Friend Function AtuendoDelGestoParaArnes(npcFormID As UInteger, state As NPCVisualState, esAzar As Boolean) _
            As (Entradas As List(Of OutfitComboEntry), Reconstruidas As Boolean, Indice As Integer)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        Return AtuendoDelGesto(state, AtuendoEnPantallaDelGesto(npcFormID, _renderHost, esAzar))
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes: las entradas del combo son la PRIMERA de las dos resoluciones del
    ''' atuendo (la que samplea las listas niveladas). El render principal se viste con la seleccionada; sin
    ''' esto, un gate solo puede medir la SEGUNDA (el respaldo por DOFT crudo del colector) y no ve el hueco.</summary>
    Friend Function EntradasDeAtuendoParaArnes(state As NPCVisualState) As List(Of OutfitComboEntry)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        Return BuildOutfitComboEntries(state)
    End Function
#End If

    ''' <summary>Envoltura de <see cref="AddOutfitEntryIfPresent"/> que aísla el fallo a UNA entrada.
    ''' <para>⛔ El aviso va con CAUSA y tipo: un catch que se traga la excepción es lo que esta tanda
    ''' vino a terminar. Lo que se decide acá es el ALCANCE del daño, no si se reporta.</para></summary>
    Private Sub AgregarEntradaDeAtuendo(entries As List(Of OutfitComboEntry), otftFormID As UInteger,
                                        kind As OutfitSlotKind, slotName As String)
        Try
            AddOutfitEntryIfPresent(entries, otftFormID, kind, slotName)
        Catch ex As Exception
            Logger.LogLazy(Function() $"[OUTFIT-COMBO] la entrada '{slotName}' (OTFT {otftFormID:X8}) se " &
                                      $"saltea: {ex.GetType().Name}: {ex.Message}")
        End Try
    End Sub

    Private Sub AddOutfitEntryIfPresent(entries As List(Of OutfitComboEntry), otftFormID As UInteger, kind As OutfitSlotKind, slotName As String)
        If otftFormID = 0UI Then Return

        ' Outfit draft (Create tab): ARMO items render directly; LVLI items are sampled to their cached
        ' realization (stable until Reroll). ProyeccionesDelBorrador does that flattening so the render shows
        ' the current realization. Slot conflicts handled downstream by SelectWinningCandidates.
        ' ⛔ LA FOTO, no la lista viva: esto corre adentro de `Await Task.Run` (los tres sitios de
        ' `BuildOutfitComboEntries`) mientras el hilo de UI puede estar agregando, sacando o editando.
        Dim draft = OutfitDraftParaRender(otftFormID)
        If draft IsNot Nothing Then
            ' ⛔ SEGUNDA PUERTA de la misma ley, y la encontró el gate, no yo: acá también se publicaba el
            ' contexto de keywords VACÍO mientras la rama del OTFT real, treinta líneas más abajo, sí lo
            ' llena. Con el vacío sólo aplican las combinaciones OBTS `Default`. Medido: 331 de 1.067 ARMO
            ' del orden de carga de FO4 tienen combinaciones GATEADAS POR KEYWORD — 1.191 en total —, así
            ' que no es un caso de borde.
            ' Las DOS proyecciones de UNA pasada: no pueden discrepar entre si.
            Dim proy = ProyeccionesDelBorrador(draft)
            entries.Add(New OutfitComboEntry With {
                .Label = $"{slotName} — {draft.Record.EditorID} ({proy.Armos.Count} pcs) [draft]",
                .SlotKind = kind,
                .OutfitFormID = otftFormID,
                .SampledArmorFormIDs = proy.Armos,
                .SampledArmorCaminos = proy.Caminos,
                .DelBorrador = True
            })
            Return
        End If

        Dim version = _pluginManager.VersionDeRegistros   ' rev6-52: read BEFORE the records are read (a write meanwhile = asked again)
        Dim otftRec = _pluginManager.GetRecord(otftFormID)
        If otftRec Is Nothing OrElse otftRec.Header.Signature <> "OTFT" Then
            Return
        End If

        ' rev6-36: the outfit with the leveled-list law (OutfitResolver over LeveledListLaw.Calcular), on the session's generator (its Bloque
        ' held for the whole OTFT) at the session's List level (N = the player's level, P36-1, pre_s7\decisiones_usuario.md:151)
        Dim warnings As New List(Of String)
        Dim nivel = NpcStateResolver.NivelDeLaSesion
        Dim picks = OutfitResolver.SampleOutfitWithKeywords(otftFormID, _pluginManager, NpcStateResolver.Generador, nivel, warnings)
        For Each w In warnings
        Next

        Dim sampled = picks.Select(Function(p) p.ArmoFormID).ToList()
        Dim otftLabel = If(otftRec.EditorID <> "", otftRec.EditorID, otftFormID.ToString("X8"))
        entries.Add(New OutfitComboEntry With {
            .Label = $"{slotName} — {otftLabel} ({sampled.Count} pcs)",
            .SlotKind = kind,
            .OutfitFormID = otftFormID,
            .SampledArmorFormIDs = sampled,
            .SampledArmorCaminos = CaminosDe(picks),
            .Nivel = nivel,
            .Version = version
        })
    End Sub

    ' RenderVariantAsync and PopulateVariantNodes removed — replaced by on-demand RenderCurrentStateAsync + outfit combo.

    Private Async Function EnsureAssetDictionaryAsync() As Task
        Dim loadTask As Task = Nothing

        SyncLock _assetDictionaryLock
            If _assetDictionaryLoadTask Is Nothing Then
                ToolStripProgressBar1.Visible = True
                ToolStripProgressBar1.Minimum = 0
                ToolStripProgressBar1.Maximum = 1
                ToolStripProgressBar1.Value = 0

                Dim progress = New Progress(Of (Stepn As String, Value As Integer, Max As Integer))(
                    Sub(info) UpdateAssetLoadProgress(info)
                )

                Dim cacheDir = IO.Path.Combine(Application.StartupPath, "Caches")
                IO.Directory.CreateDirectory(cacheDir)
                FilesDictionary_class.CacheDirectory = cacheDir
                ' .ssf (Segment Sub-File) maps BSSubIndexTriShape SubSegment BoneIDs to symbolic
                ' gore-zone names for FO4 actor meshes. .sclp (ARMA Sculpt) carries per-bone
                ' translation/scale deltas referenced by ARMA records. Both are NPC-rendering
                ' specific so they're registered here, not in the shared library default set.
                ' (RaceMenu/LooksMenu config — .ini/.jslot/.slot, and Papyrus .pex/.psc — lives in the library's
                ' DEFAULT set: both plugins read it through the game's archive layer, so it is not
                ' NPC-Manager-specific. Only the SSE editors PARSE the .pex, via RaceMenuPaintCatalog below.)
                _assetDictionaryLoadTask = FilesDictionary_class.Fill_DictionaryAsync(_dataPath, progress)
            End If

            loadTask = _assetDictionaryLoadTask
        End SyncLock

        Await loadTask

        ' Drenar SIEMPRE (la cola de FilesDictionary crece un item por archivo escaneado si nadie la vacia);
        ' el desglose es diagnostico y va gateado — o se loguea, o no se calcula (no dejar un
        ' `For Each ... Next` de cuerpo vacio que arme datos que nadie usa).
        Dim scanReport = FilesDictionary_class.DrainScanReport()
        If Logger.Enabled AndAlso scanReport.Count > 0 Then
            Dim hits As Integer = 0
            For Each r In scanReport
                If r.CacheHit Then hits += 1
            Next
            Dim total = scanReport.Count
            Dim misses = total - hits
            Logger.LogLazy(Function() $"[ASSET-SCAN] archives={total} indexCacheHits={hits} rescans={misses}")
            For Each r In scanReport
                Dim nm = r.ArchiveName, hit = r.CacheHit
                Logger.LogLazy(Function() $"[ASSET-SCAN]   '{nm}' {If(hit, "cache", "RESCAN")}")
            Next
        End If


        ' LOS CATÁLOGOS SE POBLAN EN UN SITIO COMPARTIDO. Estaban acá adentro, o sea que sólo
        ' existían si el usuario abría la GUI: BakeAllRunner y FO4_FaceTint_CLI nunca ejecutan MainForm,
        ' así que el bake headless de Skyrim corría con RaceCompatCatalog = Nothing y horneaba
        ' head-parts DISTINTOS de los que hornea la GUI para el mismo NPC. Ver NpcSessionCatalogs.
        NpcSessionCatalogs.EnsureLoaded(_pluginManager)

        ' Asset dictionary ready; hide the progress bar.
        If InvokeRequired Then
            BeginInvoke(Sub() ToolStripProgressBar1.Visible = False)
        Else
            ToolStripProgressBar1.Visible = False
        End If
    End Function




    ''' <summary>Refresca los insumos del <see cref="HeadBakeService"/> vivo (si hay). Devuelve True si la
    ''' firma cambió, o sea si el próximo paso de morphs va a re-hornear.
    ''' <para>Hace falta en TODO camino que cambie FMRS / morphs de chargen / body-weight sin rearmar el
    ''' composite de morphs: sin esto el servicio conserva la firma con la que nació y devuelve el horneado
    ''' cacheado, con lo que el cambio no se ve. Los caminos que SÍ rearman el composite ya se refrescan
    ''' dentro de <see cref="BuildCompositeMorphResolver"/>.</para></summary>
    Friend Function RefreshHeadBakeInputs(host As NpcRenderHost) As Boolean
        If host Is Nothing Then Return False
        Dim hb = host.LastHeadBakeService
        If hb Is Nothing OrElse hb.RegisteredCount = 0 Then Return False
        Dim bs As FaceGenBuildPipeline.BakeState = Nothing
        Dim sg As String = ""
        Dim ac As Boolean = True
        If Not TryBuildHeadBakeInputs(host.LastRenderedState, host, bs, sg, ac) Then Return False
        Return hb.UpdateInputs(bs, sg, ac)
    End Function

#If DEBUG Then
    ''' <summary>Arma el <c>BakeState</c> + la firma del head-bake HONRANDO LOS TOGGLES. Extraído para que
    ''' <see cref="BuildHeadBakeService"/> (render completo) y <see cref="BuildCompositeMorphResolver"/>
    ''' (los SEIS handlers de toggle) usen exactamente los mismos insumos — si divergieran, un toggle
    ''' cambiaría la firma pero no el estado con el que se hornea, o al revés.</summary>
    ''' <summary>⛔⛔ Costura de arnes: corre el HORNEADO DE CABEZA del repintado sobre un estado ya
    ''' resuelto, para que el medidor de costo pueda contar SUS caminatas de la cadena.
    ''' <para>El corchete del medidor envolvia `ResolveNPCBaseState` y DECLARABA que los lectores quedaban
    ''' afuera. Con esa declaracion la ley «la base se arma UNA VEZ por NPC» era cierta en el tramo medido y
    ''' NO SE SABIA en el repintado, que caminaba TRES veces. Cerradas las dos de mas, se puede medir.</para>
    ''' <para>⛔ El anfitrion va SIN control de vista: esta funcion resuelve insumos, no dibuja. Si algun dia
    ''' el camino tocara el control, esto reventaria EN EL GATE en vez de mentir -- y el gate lo reporta como
    ''' NO MEDIDO, nunca como verde.</para>
    ''' <returns>True si el horneado de cabeza pudo armar sus insumos. False = sujeto sin cara: el caso NO
    ''' puede contarlo, o pasaria en vacio.</returns></summary>
    Friend Function HorneadoDeCabezaParaArnes(state As NPCVisualState) As Boolean
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.HorneadoDeCabezaParaArnes")
        Dim host As New NpcRenderHost(Nothing)
        Dim bakeState As FaceGenBuildPipeline.BakeState = Nothing
        Dim firma As String = ""
        Dim chargen As Boolean = True
        If Not TryBuildHeadBakeInputs(state, host, bakeState, firma, chargen) Then Return False
        Return bakeState IsNot Nothing
    End Function
#End If

    Private Function TryBuildHeadBakeInputs(state As NPCVisualState, host As NpcRenderHost,
                                             ByRef bakeState As FaceGenBuildPipeline.BakeState,
                                             ByRef signature As String, ByRef applyChargen As Boolean) As Boolean
        bakeState = Nothing : signature = "" : applyChargen = True
        If state Is Nothing OrElse host Is Nothing Then Return False
        applyChargen = host.Toggles Is Nothing OrElse host.Toggles.ApplyVertexMorphs
        ' ⛔⛔ CON EL RESOLVEDOR DE HOJA DEL RENDER. Este es el horneado de cabeza DEL PROPIO RENDER:
        ' tiene pantalla, asi que la hoja de una lista nivelada ya esta elegida y es la que el usuario esta
        ' viendo. Sin pasarla, esta llamada caminaba la cadena por su cuenta y podia clavar OTRA hoja: dos
        ' terminales distintos DENTRO DEL MISMO REPINTADO, o sea la cara de un NPC sobre el cuerpo de otro.
        ' ⛔ CENSO de quien pasa el resolvedor de hoja, porque aca habia una frase que decia "la linea
        ' de comandos y el masivo no lo pasan" y es FALSA: el masivo de la interfaz SI lo pasa.
        '   lo pasan (6): `BuildCharGenSingle` x2, `BuildCharGenForSelectionAsync` x2 --el masivo de la
        '                 interfaz-- y el horneado del guardado x2.
        '   no lo pasa (1): `BakeAllRunner`, la linea de comandos, que no tiene pantalla: ahi la primera
        '                 hoja es la regla y esta declarada en la sede.
        ' ⛔ Y lo que la frase vieja se callaba: en el masivo de la interfaz `ResolveLvlnPick_Friend`
        ' ancla la hoja MOSTRADA solo para el NPC que esta en pantalla; para los demas del lote cae a la
        ' primera hoja igual. O sea que "con pantalla" no significa "anclado" para todo el lote.
        ' ⛔⛔ SIN CAMINAR LA CADENA. Aca se llamaba a `ResolveOverlaidNpcData`, que camina para
        ' armar la BASE -- y la base YA VIAJA en el estado. Era la segunda de DOS caminatas del mismo
        ' repintado, con la misma ley, y cada una re-parsea el record, sondea la cadena, arma la sombra
        ' del terminal y copia el record. Con la base del estado, componer no camina.
        ' ⛔ Es EL MISMO compuesto que el del dibujo --`OverlayDeDibujo` devuelve la autoria del
        ' root-- y lo que hace distinto al horneado es la BASE sobre la que se compone, no el overlay.
        ' El resolvedor de hoja ya no hace falta aca porque no hay cadena que recorrer: la hoja la eligio
        ' la resolucion del estado, que es la que el usuario esta viendo.
        ' ⛔ LA SEDE DE HEAD PARTS VA SIEMPRE QUE VAYA EL RESOLVEDOR DE LA PLANTILLA DE PIEL: los
        ' dos sirven a la MISMA rama y no sirven por separado. Acá faltaba — era el segundo de tres
        ' sitios que la omitían, junto con `AplicarOverlayDeDibujo` y `BakeAllRunner`.
        Dim npcData = NpcRecordOverlay.ComponerAutoriaSobre(state.RecordBase, state.RootNpcFormID,
                                                            _appliedPresets, _ctx.PluginManager,
                                                            AddressOf ResolveLmSkinTemplate,
                                                            AddressOf _ctx.ParseRaceCanonCached,
                                                            _resHeadParts)
        If npcData Is Nothing Then Return False

        ' FMRS OFF ⇒ BakeState sin regiones faciales ⇒ FmrsPose = Nothing ⇒ la base sale en bind pose,
        ' que es exactamente lo que el checkbox significa ("Off = bind pose de esos huesos").
        Dim boneMorphsOn = host.Toggles IsNot Nothing AndAlso host.Toggles.ApplyBoneMorphs AndAlso
                           Not host.PreviewGenderOverride.HasValue
        Dim regionsFile As FacialBoneRegionsFile = Nothing
        If boneMorphsOn Then
            Dim raceRec = _ctx.PluginManager.GetRecord(npcData.Record.Race)
            If raceRec IsNot Nothing AndAlso raceRec.Header.Signature = "RACE" Then
                regionsFile = NpcMorphPoseResolver.GetFacialBoneRegionsForFmriResolution(
                    Canon.CanonRecords.Race(raceRec, _ctx.PluginManager), npcData.Record.ConfigurationFlagsFemale)
            End If
        End If

        ' ⛔ CON la hoja MOSTRADA: este es el horneado de cabeza del propio render.
        ' ⛔ Y CON EL RECORD QUE YA SE RESOLVIO ARRIBA: eran dos caminatas de la MISMA cadena con la
        ' MISMA ley dentro de un solo repintado, y cada una re-parsea, sondea y copia el record.
        bakeState = FaceGenBuildPipeline.BuildBakeState(state.FormID, _ctx.PluginManager, _appliedPresets,
                                                       regionsFile, HojaDeListaPara(state.RootNpcFormID),
                                                       npcDataResuelto:=npcData,
                                                       cadenaDeHeadParts:=HeadPartResolver.BakeShapeChain(state.RaceFormID, state.IsFemale, state.HeadPartFormIDs, _resHeadParts))
        If bakeState Is Nothing Then Return False
        ' Body-weight OFF ⇒ sin MWGT/MRSV en el bake, igual que el render deja la pose sin peso.
        ' Mutar acá es seguro: ResolveOverlaidNpcData devuelve un parse FRESCO (GetParsedNpc no cachea).
        If host.Toggles IsNot Nothing AndAlso Not host.Toggles.ApplyBodyWeight AndAlso bakeState.NpcData IsNot Nothing Then
            ' El centinela en los tres, SIEMPRE (pre-S7 paso 11, rev11-04): un record sin MWGT ya no es «sin peso» -- el motor le deja
            ' el 1/3 del constructor (PesoQueLeeElMotor) --, asi que para apagar el peso del bake hay que escribirlo tambien ahi. Es el
            ' parse fresco del bake (no se guarda): crear el subrecord en esta copia no toca el archivo.
            bakeState.NpcData.Record.PonerPesoDelCuerpo(0, Nothing)
            bakeState.NpcData.Record.PonerPesoDelCuerpo(1, Nothing)
            bakeState.NpcData.Record.PonerPesoDelCuerpo(2, Nothing)
        End If
        signature = HeadBakeService.BuildSignature(bakeState.NpcData, npcData.Record.Race, host.Toggles)
        Return True
    End Function

    ''' <summary>Arma el <see cref="HeadBakeService"/> del NPC actual, o <c>Nothing</c> si el gate está
    ''' apagado o no hay shapes gateadas. Cada shape del NIF PLANO que el collector dejó sin redirigir trae
    ''' en <c>renderData.ShapeFaceBonesKeys</c> el dictKey de su hermano <c>_faceBones</c>: se carga ese NIF
    ''' (uno por key, cacheado) y se aparea la shape por nombre normalizado + VertexCount, que es la MISMA
    ''' regla que usa el driver del motor.
    ''' <para><b>Guarda por candidato</b>: si alguna shape del NIF no aparea, no se registra NINGUNA de ese
    ''' NIF y todas quedan como estaban — degrada, no rompe.</para>
    ''' <para><b>Los toggles se honran acá</b>, construyendo el <c>BakeState</c> con o sin FMRS: es lo que
    ''' mantiene vivo el checkbox de bone-morphs ahora que la deformación vive en las posiciones horneadas
    ''' y no en los huesos.</para></summary>
    Private Function BuildHeadBakeService(state As NPCVisualState, renderData As PreviewResolutionResult,
                                           host As NpcRenderHost) As HeadBakeService
        If Not NPC_Config.IsHeadBakeActive() Then Return Nothing
        If renderData Is Nothing OrElse renderData.ShapeFaceBonesKeys.Count = 0 Then Return Nothing
        If state Is Nothing OrElse host Is Nothing Then Return Nothing

        Try
            Dim bakeState As FaceGenBuildPipeline.BakeState = Nothing
            Dim sig As String = ""
            Dim applyChargen As Boolean = True
            If Not TryBuildHeadBakeInputs(state, host, bakeState, sig, applyChargen) Then Return Nothing
            Dim svc As New HeadBakeService(bakeState, sig, applyChargen)

            ' Un NIF `_faceBones` por dictKey (varias shapes lo comparten).
            Dim fbnsByKey As New Dictionary(Of String, Nifcontent_Class_Manolo)(StringComparer.OrdinalIgnoreCase)
            ' Agrupar por key para poder aplicar la guarda "todas o ninguna".
            For Each grp In renderData.ShapeFaceBonesKeys.GroupBy(Function(kv) kv.Value, StringComparer.OrdinalIgnoreCase)
                Dim fbnsNif As Nifcontent_Class_Manolo = Nothing
                If Not fbnsByKey.TryGetValue(grp.Key, fbnsNif) Then
                    Dim bytes = MeshPathHelpers.TryLoadMeshBytes(grp.Key)
                    If bytes IsNot Nothing Then
                        Try
                            fbnsNif = New Nifcontent_Class_Manolo()
                            fbnsNif.Load_Manolo(bytes)
                        Catch ex As Exception
                            fbnsNif = Nothing
                        End Try
                    End If
                    fbnsByKey(grp.Key) = fbnsNif
                End If
                If fbnsNif Is Nothing Then Continue For

                ' Índice de las shapes del `_faceBones` por (nombre sin sufijo, VertexCount).
                Dim fbnsIdx As New Dictionary(Of String, INiShape)(StringComparer.OrdinalIgnoreCase)
                For Each fs In fbnsNif.GetShapes()
                    Dim nm = NameUtils.StripFaceBonesSuffix(If(fs.Name?.String, ""))
                    If nm = "" Then Continue For
                    fbnsIdx($"{nm}|{ShapeGeometryFactory.[For](fs, fbnsNif).VertexCount}") = fs
                Next

                ' Pasada 1: aparear TODAS antes de registrar ninguna (guarda por candidato).
                Dim pend As New List(Of (Flat As IRenderableShape, Fbns As INiShape))
                Dim allPaired As Boolean = True
                For Each kv In grp
                    Dim flat = kv.Key
                    If flat.NifShape Is Nothing OrElse flat.NifContent Is Nothing Then allPaired = False : Exit For
                    Dim key = $"{NameUtils.StripFaceBonesSuffix(If(flat.NifShape.Name?.String, ""))}|{ShapeGeometryFactory.[For](flat.NifShape, flat.NifContent).VertexCount}"
                    Dim fbShape As INiShape = Nothing
                    If Not fbnsIdx.TryGetValue(key, fbShape) Then allPaired = False : Exit For
                    pend.Add((flat, fbShape))
                Next
                If Not allPaired Then
                    Dim keyLog = grp.Key
                    Logger.LogLazy(Function() $"[HEAD-BAKE] '{keyLog}': alguna shape no aparea -> se deja como antes (sin hornear)")
                    Continue For
                End If

                ' Pasada 2: registrar.
                For Each pr In pend
                    ' cg va CRUDO (el path real siempre): la decisión "aplicar o no" es VIVA en el servicio
                    ' (_applyChargen), porque el toggle vertex-morphs se conmuta sin re-registrar las Entry.
                    Dim cg As String = "" : renderData.ShapeChargenTriPaths.TryGetValue(pr.Flat, cg)
                    Dim rm As String = "" : renderData.ShapeRaceMorphTriPaths.TryGetValue(pr.Flat, rm)
                    svc.Register(pr.Flat.NifContent, pr.Flat.NifShape, fbnsNif, pr.Fbns, cg, rm)
                Next
            Next

            If svc.RegisteredCount = 0 Then Return Nothing
            Return svc
        Catch ex As Exception
            Logger.LogLazy(Function() $"[HEAD-BAKE] fallo armando el servicio: {ex.GetType().Name}: {ex.Message}")
            Return Nothing
        End Try
    End Function

    ''' <summary>Compone los resolvers de morph de cara y de cuerpo. Los morphs de cara (FRTRI003) y los de
    ''' BodySlide (PIRT) viajan por el mismo MorphPlan pero nunca chocan: el lookup de cada shape se hace
    ''' contra su PROPIO <c>.tri</c>. MultiMorphResolver junta las listas de canales y ApplyMorphPlan las
    ''' recorre todas por shape, de forma uniforme.
    ''' <para>Los toggles son granulares por pipeline: uno gatea los canales de FORMA de la cara (en SSE, vía
    ''' applyChargenMorphs; el SkinnyMorph del peso sigue al toggle de body-weight) y otro gatea únicamente
    ''' el resolver PIRT del cuerpo.</para></summary>
    Friend Function BuildCompositeMorphResolver(state As NPCVisualState, renderData As PreviewResolutionResult, Optional host As NpcRenderHost = Nothing) As IMorphResolver
        If host Is Nothing Then host = _renderHost
        Dim face As IMorphResolver = Nothing
        ' SSE: el SkinnyMorph (weight de cabeza/pelo) vive DENTRO del plan de cara, así que el face
        ' resolver se construye también con "Vertex morphs" OFF mientras "Body weight" esté ON — el
        ' resolver recibe applyChargenMorphs:=Toggles.ApplyVertexMorphs y suprime la FORMA pero no el
        ' weight (antes: OFF mataba el resolver entero ⇒ cabeza en peso neutro + cuerpo _0/_1 lerpeado
        ' ⇒ costura de cuello). FO4: sin SkinnyMorph en el plan ⇒ gate por ApplyVertexMorphs como siempre.
        Dim sseNeedsFaceForWeight = Config_App.Current IsNot Nothing AndAlso
            Config_App.Current.Game = Config_App.Game_Enum.Skyrim AndAlso host.Toggles.ApplyBodyWeight
        If host.Toggles.ApplyVertexMorphs OrElse sseNeedsFaceForWeight Then
            face = _morphPoseResolver.BuildFaceMorphResolver(state, renderData, host)
        End If
        Dim body = _morphPoseResolver.BuildBodyMorphResolver(state, renderData, host)
        ' SSE vanilla body-weight (_0/_1) vertex LERP. SSE-only (Nothing on FO4), so this is inert for
        ' FO4 and MultiMorphResolver filters the null. Ordered after face, before BodySlide.
        Dim sseBodyWeight = _morphPoseResolver.BuildSseBodyWeightResolver(state, renderData, host)
        ' SSE HEAD/HAIR weight morph is now folded into the FACE resolver's plan (SkinnyMorph channel added by
        ' BuildFaceMorphPlanFromNam9 from each shape's own mesh tri), so head+hair track the body neck across
        ' weight per-part and race-aware — no separate head-weight resolver / hardcoded delta table.
        ' Hair zap resolver: emite el/los canal(es) de zap para las shapes Hair {30,31} marcadas con
        ' ZapParts (Top/Long/Both) según el modelo complementario main/hairline. Gated por "Render
        ' headwear": OFF → no se engancha → la mesh se destapa en el próximo pase de morphs (igual que la
        ' oclusión de la mesh entera). Se incluye INDEPENDIENTE de los morphs face/body (un NPC con ambos
        ' morphs OFF igual debe zapear bajo gorra), y debe ser el ÚLTIMO delegate del composite así su
        ' canal de zap se agrega después de los canales de posición — el orden no afecta el resultado
        ' (zap = mask, position = vertex) pero mantiene el zap visible al final del plan.
        Dim hairTopZap = _morphPoseResolver.BuildHairTopZapResolver(renderData, host)

        ' Junta los delegates no-nulos. MultiMorphResolver filtra nulls, así que paso los tres.
        ' Camino head-bake — REFRESCAR LOS INSUMOS PRIMERO, ANTES de cualquier early-return.
        ' Esto va arriba del `delegates.Length = 0` a propósito: los seis handlers de toggle rearman el
        ' composite y marcan Morphs pero NO pasan por BuildRenderPlan, así que este es el único punto donde
        ' el servicio se entera de que cambió un toggle. Si vive DESPUÉS del early-return, entonces cuando el
        ' composite queda vacío (p.ej. vertex-morphs OFF y ningún otro canal — depende del estado de los
        ' OTROS checkboxes) el refresh se saltea, el servicio conserva la firma vieja y el provider NO
        ' re-hornea ⇒ el toggle "a veces anda a veces no". El provider (IBaseGeometryProvider) es
        ' independiente del MorphResolver: re-hornea con sólo cambiar la firma, aunque el composite sea Nothing.
        Dim hb = host?.LastHeadBakeService
        Dim headBakeActive = hb IsNot Nothing AndAlso hb.RegisteredCount > 0
        If headBakeActive Then
            Dim bs As FaceGenBuildPipeline.BakeState = Nothing
            Dim sg As String = ""
            Dim ac As Boolean = True
            If TryBuildHeadBakeInputs(state, host, bs, sg, ac) Then hb.UpdateInputs(bs, sg, ac)
        End If

        Dim delegates = New IMorphResolver() {face, sseBodyWeight, body, hairTopZap}.Where(Function(r) r IsNot Nothing).ToArray()
        ' Composite vacío ⇒ no hay canales que emitir. El provider igual re-horneó (refresh de arriba), así
        ' que las shapes gateadas ya tienen su base correcta; devolver Nothing para el MorphResolver es sano.
        If delegates.Length = 0 Then Return Nothing
        Dim composite As IMorphResolver = If(delegates.Length = 1, delegates(0), New MultiMorphResolver(delegates))

        ' En las shapes gateadas la base YA trae los morphs de chargen (el bake los aplica, igual que el CK).
        ' Emitirlos otra vez como canal los aplicaría DOS VECES ⇒ se filtran los canales de POSICIÓN y sólo
        ' pasan los de ZAP.
        If headBakeActive Then Return New HeadBakeZapOnlyResolver(composite, hb)
        Return composite
    End Function

    ''' <summary>Envoltorio del composite para el camino head-bake: en las shapes gateadas devuelve SÓLO
    ''' los canales <c>IsZap</c>; en las demás delega tal cual. Ver el porqué en
    ''' <see cref="HeadBakeService.IsGated"/>.
    ''' <para>PROVISORIO junto con el resto del gate: cuando se borre el toggle, esto se queda (el
    ''' filtro es parte del camino definitivo), pero el <c>If hb IsNot Nothing</c> deja de hacer falta.</para></summary>
    Private NotInheritable Class HeadBakeZapOnlyResolver
        Implements IMorphResolver
        Private ReadOnly _inner As IMorphResolver
        Private ReadOnly _svc As HeadBakeService
        Public Sub New(inner As IMorphResolver, svc As HeadBakeService)
            _inner = inner : _svc = svc
        End Sub
        Public Function ResolveMorphPlan(shape As IRenderableShape, geom As SkinnedGeometry) As MorphPlan _
            Implements IMorphResolver.ResolveMorphPlan
            Dim plan = _inner?.ResolveMorphPlan(shape, geom)
            If plan Is Nothing OrElse Not _svc.IsGated(shape) Then Return plan
            If plan.Channels Is Nothing OrElse plan.Channels.Count = 0 Then Return plan
            Dim zaps = plan.Channels.Where(Function(c) c IsNot Nothing AndAlso c.IsZap).ToList()
            If zaps.Count = plan.Channels.Count Then Return plan
            Dim outPlan As New MorphPlan()
            For Each z In zaps : outPlan.Channels.Add(z) : Next
            Return outPlan
        End Function
    End Class


    ''' <summary>SkeletonInstance por NPC con las tres fuentes del engine, en orden:
    ''' RACE.ANAM (base) → BPTD.MODL (skeleton real vía RACE.GNAM; aporta el SkeletonRef de robots)
    ''' → face bones (convención de filesystem `_[gender_]faceBones.nif`, solo chargen).
    ''' El inject de cloth bones (PrepareForShapes) va AL FINAL: antes del merge esos bones
    ''' figuran como missing y el inject falla en silencio. Detalle: memoria
    ''' 25-cloth-inyeccion-de-huesos / 24-robots-huesos-inyectados. El caller aplica ApplyPose después.</summary>
    Private Function PrepareSkeleton(state As NPCVisualState, renderData As PreviewResolutionResult) As SkeletonInstance
        Dim s As New SkeletonInstance()
        ' Source 1: RACE.ANAM (the raw sex, 0x140510340: renderData.SkeletonKey)
        s.LoadFromKey(renderData.SkeletonKey)
        ' pre-S7 paso 8 (prenda-huesos, user decision of 9-dic): the name of the actor's [biped+8] (GameAttachLaw.NodoDelBipedDelActor:
        ' Fallout 4 the Root part's node of the race's BPTD, Skyrim SE "NPC Root [Root]"), the anchor of what the biped hangs there
        Dim esSse = Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim
        Dim nodoDeLaParteRaiz As String = Nothing
        If Not esSse AndAlso state IsNot Nothing Then
            Dim raceRecB8 = _ctx.PluginManager.GetRecord(state.RaceFormID)
            If raceRecB8 IsNot Nothing AndAlso raceRecB8.Header.Signature = "RACE" Then
                nodoDeLaParteRaiz = ConnectPointTreeLaw.NodoDeLaParteRaizDeLaRaza(_ctx.ParseRaceCanonCached(raceRecB8), _ctx.PluginManager)
            End If
        End If
        s.NodoDelBiped = GameAttachLaw.NodoDelBipedDelActor(esSse, nodoDeLaParteRaiz)
        ' pre-S7 paso 5 (unit 25): the actor's 3D root takes the scene's local (REFR::Load3D), BEFORE the pass A re-expresses the rig
        s.PonerLaRaizDelActorEnEscena()
        ' Source 1b: HKX de animación (behavior rigName) como base AUTORITATIVA — huesos compartidos al world
        ' del HKX + agrega solo-HKX (Weapon/IK, chunk-bones de robot + C-). HKX Nothing → no-op (fallback NIF).
        ' pre-S7 paso 5 (unit 21, rev-03; user decision of 7-dec, pre_s7\decisiones_usuario.md:119-120): the rig of the SAME project the law
        ' picks for the animation (NpcStateFactory.ParaLosRasgos: the animation sex, with «Ungendered» and bit 19), the one the bar uses
        ' (project → character → rigName). A woman of Skyrim SE with bit 19 gets the man's rig over her skeleton_female.nif.
        ' The loads are memoized (caches die with the load order, see InvalidateParseCaches): the project's rig path, and the rig's bytes by
        ' that path, so a render with N distinct ARMAs loads each skeleton source once. The SkeletonInstance assembly stays per-call.
        Try
            Dim rbRig = NpcStateFactory.ParaLosRasgos(state, _pluginManager)
            Dim rigPath = If(rbRig Is Nothing OrElse String.IsNullOrEmpty(rbRig.Project), "",
                             _rigDelProyectoCache.GetOrAdd(rbRig.Project,
                                 Function(p) If(BehaviorClipEnumerator.ResolveHavokSkeleton(rbRig, AddressOf LoadAnimHkxBytes), "")))
            Dim hkxBytes = If(rigPath = "", Nothing, _skelHkxBytesCache.GetOrAdd(rigPath, Function(r) LoadAnimHkxBytes(r)))
            If hkxBytes IsNot Nothing Then
                Dim merged = s.MergeHkxSkeleton(hkxBytes)
                Logger.LogLazy(Function() $"[PREP-SKEL] HKX base merge: {merged} bones (hkxBytes={hkxBytes.Length})")
            End If
        Catch ex As Exception
            Logger.LogLazy(Function() $"[PREP-SKEL] HKX base merge failed (fallback NIF): {ex.GetType().Name}: {ex.Message}")
        End Try
        ' Source 2: BPTD.MODL (vía RACE.GNAM) — memoizado en el contexto, que es el único dueño de estos
        ' bytes (el render es su llamador).
        Dim bptdBytes = _ctx.BptdSkeletonBytesCached(state.RaceFormID)
        If bptdBytes IsNot Nothing Then s.MergeAdditionalSkeleton(bptdBytes)
        ' Source 3: Face bones convention (chargen-only; convención filesystem, no engine record). The face is the 3D's: raw sex.
        Dim faceBytes = _skelFaceBytesCache.GetOrAdd((state.RaceFormID, state.IsFemale),
            Function(k) FaceSkeletonResolver.TryLoadFaceSkeletonBytes(k.Race, k.Female, _pluginManager))
        If faceBytes IsNot Nothing Then s.MergeAdditionalSkeleton(faceBytes)
        s.PrepareForShapes(renderData.Shapes)
        Return s
    End Function

    Private Sub UpdateAssetLoadProgress(info As (Stepn As String, Value As Integer, Max As Integer))
        ToolStripProgressBar1.Visible = True
        ToolStripProgressBar1.Minimum = 0
        ToolStripProgressBar1.Maximum = Math.Max(1, info.Max)
        ToolStripProgressBar1.Value = Math.Max(0, Math.Min(info.Value, ToolStripProgressBar1.Maximum))
        SetStatus(info.Stepn)
    End Sub


    ' === Power-armor gating (registry-derived, no hardcoded race/FormID list) ===
    ' FO4 carries armor type in KWDA, not BOD2 (BOD2 = slot flags only). A piece is power armor iff its
    ' ARMO has the ArmorTypePower keyword; a race is a power-armor race iff its RACE.WNAM (Skin) ARMO is
    ' itself power armor (vanilla PowerArmorRace.WNAM = SkinPowerArmor [ArmorTypePower]). PA armatures also
    ' list HumanRace (for the inventory model), so the per-ARMA race check alone leaks PA pieces onto humans
    ' mounted wrong — hence this gate. The ArmorTypePower KYWD is resolved by EditorID (canonical schema
    ' name; one vanilla keyword mods reference but never redefine), so no FormID is hardcoded.
    Private _armorTypePowerKywdResolved As Boolean = False
    Private _armorTypePowerKywdFid As UInteger = 0UI

    ''' <summary>FormID of the vanilla <c>ArmorTypePower</c> KYWD, found once by EditorID. 0 if the load
    ''' order has no such keyword (then the gate is inert).</summary>
    Private Function ArmorTypePowerKeywordFid() As UInteger
        If Not _armorTypePowerKywdResolved Then
            _armorTypePowerKywdResolved = True
            _armorTypePowerKywdFid = FindArmorTypePowerKeywordFid(_pluginManager)
        End If
        Return _armorTypePowerKywdFid
    End Function

    ''' <summary>Shared core of <see cref="ArmorTypePowerKeywordFid"/>: EditorID scan for the vanilla
    ''' ArmorTypePower KYWD. 0 when the load order has no such keyword (gate inert — e.g. Skyrim, which
    ''' has no PA concept). Used by the cached instance resolver above AND by the bake path
    ''' (FaceGenBuilder.ResolveOutfitHeadwearSlots) so both apply the SAME keyword rule (RENDER == BAKE).</summary>
    Friend Shared Function FindArmorTypePowerKeywordFid(pluginManager As PluginManager) As UInteger
        Dim kywds = pluginManager.GetRecordsOfType("KYWD")
        If kywds IsNot Nothing Then
            For Each kw In kywds
                If kw IsNot Nothing AndAlso String.Equals(kw.EditorID, "ArmorTypePower", StringComparison.OrdinalIgnoreCase) Then
                    Return kw.Header.FormID
                End If
            Next
        End If
        Return 0UI
    End Function

    ''' <summary>Shared core of the PA piece rule (see gate comment above): a piece is power armor iff
    ''' its ARMO carries the ArmorTypePower keyword. Takes parsed data so draft-aware callers pass ctx
    ''' parses and the bake passes RecordParsers-direct parses — single source (RENDER == BAKE).</summary>
    Friend Shared Function IsPowerArmorArmoData(armo As Canon.IArmo, armorTypePowerKywdFid As UInteger) As Boolean
        Return armorTypePowerKywdFid <> 0UI AndAlso armo IsNot Nothing AndAlso
               armo.Keywords.Any(Function(k) k.Keyword = armorTypePowerKywdFid)
    End Function

    ''' <summary>Shared core of the PA race rule: a race is a power-armor race iff its RACE.WNAM (Skin)
    ''' ARMO is itself power armor. <paramref name="getParsedArmo"/> resolves the skin ARMO (ctx-cached
    ''' in the app, RecordParsers-direct in the bake) — single source (RENDER == BAKE).</summary>
    Friend Shared Function IsPowerArmorRaceData(race As Canon.IRace, armorTypePowerKywdFid As UInteger,
                                                getParsedArmo As Func(Of UInteger, Canon.IArmo)) As Boolean
        Dim pielRaza = Canon.CanonInterpretacion.SkinDe(race)
        If armorTypePowerKywdFid = 0UI OrElse pielRaza = 0UI Then Return False
        Return IsPowerArmorArmoData(getParsedArmo(pielRaza), armorTypePowerKywdFid)
    End Function

    ''' <summary>True if the ARMO is power armor: carries the ArmorTypePower keyword.
    ''' <para>SIN CACHE, y es un cambio de esta tanda. El booleano se cacheaba por FormID del ARMO
    ''' y NO SE INVALIDABA NUNCA: dos referencias en todo el archivo, la declaracion y el
    ''' <c>GetOrAdd</c>, ningun <c>Clear()</c>. Con la vista EFECTIVA su valor pasa a depender del
    ''' ARMO TERMINAL (<c>KWDA</c> se hereda en los dos juegos: SSE +0x1D8, FO4 +0x208), o sea que
    ''' se volvia el indice inverso terminal-hijos que el diseno evita a proposito: editar o
    ''' revertir el TERMINAL dejaba el booleano rancio para toda la sesion, y ese booleano DESCARTA
    ''' EL ARMO ENTERO. Falla muda: la prenda aparece o desaparece y nada lo explica.</para>
    ''' <para>Medido antes de sacarlo: el escaneo de keywords cuesta <b>0,00169 ms por ARMO</b>
    ''' (7,13 ms sobre 4.222 en SSE; 1,82 ms sobre 1.067 en FO4), y el parseo ya lo cachea
    ''' <see cref="NpcRenderContext.GetParsedArmoCrudo"/>. El cache ahorraba eso y pagaba una falla
    ''' silenciosa.</para></summary>
    Private Function ArmoIsPowerArmor(armoFID As UInteger) As Boolean
        If armoFID = 0UI Then Return False
        Dim kFid = ArmorTypePowerKeywordFid()
        If kFid = 0UI Then Return False
        Return IsPowerArmorArmoData(_ctx.GetParsedArmoEfectivo(armoFID), kFid)
    End Function

    ''' <summary>True if the race is a power-armor race — its RACE.WNAM (Skin) ARMO is power armor. Covers
    ''' vanilla PowerArmorRace + DLC/mod PA races without a hardcoded race list. Cached per race.</summary>
    Private Function RaceIsPowerArmor(raceFID As UInteger) As Boolean
        If raceFID = 0UI Then Return False
        ' SIN CACHE, por lo mismo que `ArmoIsPowerArmor` y peor: este cacheaba por FormID de RAZA, y
        ' con la efectiva su valor pasa a depender del ARMO TERMINAL de la piel de esa raza. El
        ' comentario que lo justificaba -"a RACE.WNAM skin is never an in-memory ARMO draft"- dejo de
        ' valer: el TERMINAL de esa piel SI puede ser un borrador que el usuario esta editando. Y
        ' `ArmoIsPowerArmor` al menos tenia la rama "drafts evaluated FRESH"; este no la tenia.
        Dim rRec = _pluginManager.GetRecord(raceFID)
        If rRec Is Nothing OrElse rRec.Header.Signature <> "RACE" Then Return False
        Return IsPowerArmorRaceData(_ctx.ParseRaceCanonCached(rRec), ArmorTypePowerKeywordFid(),
                                    AddressOf _ctx.GetParsedArmoEfectivo)
    End Function








    ' Biped object slot bits moved to the shared module BipedSlots (NPC\BipedSlots.vb) so the
    ' render path, the resolvers and this form all share ONE definition. Reference them as
    ' BipedSlots.SlotBit* / BipedSlots.HEADWEAR_MASK / BipedSlots.SLOT_PIPBOY.







    ''' <summary>True if an ARMA is wearable by <paramref name="raceFid"/> for the FormIdPicker race filter — the
    ''' SAME per-ARMA race match the render/candidate paths use (<see cref="EquipResolver.ArmaMatchesRace"/> with the
    ''' RNAM "Armor Race" redirect + AdditionalRaces, via <see cref="NpcRenderContext.GetEffectiveArmorRaces"/>).
    ''' <paramref name="raceFid"/> = 0 (editor opened without a preview NPC) → True, i.e. no filtering. The ARMA
    ''' is resolved through the draft-aware <see cref="NpcRenderContext.GetParsedArma"/>, so draft ARMAs are
    ''' filtered consistently. A FormID that resolves to no ARMA returns False.</summary>
    Friend Function IsArmaRaceCompatible(armaFid As UInteger, raceFid As UInteger) As Boolean
        If raceFid = 0UI Then Return True
        Dim arma As Canon.IArma
        Try
            arma = _ctx.GetParsedArma(armaFid)
        Catch
            Return False
        End Try
        If arma Is Nothing Then Return False
        Return EquipResolver.ArmaMatchesRace(arma, raceFid, _ctx.GetEffectiveArmorRaces(raceFid))
    End Function

    ''' <summary>Same per-ARMA race rule as <see cref="IsArmaRaceCompatible"/> (RNAM + AdditionalRaces + the
    ''' RACE.RNAM Armor-Race redirect chain, identical in FO4 and Skyrim), but evaluated over LOOSE race fields
    ''' instead of a parsed record — for an ARMA draft whose panels are not committed yet, where the FormID would
    ''' still resolve to the pre-edit values. <paramref name="raceFid"/> = 0 → True (no filtering).</summary>
    Friend Function IsArmaRaceCompatible(armaRaceFormID As UInteger, additionalRaces As IEnumerable(Of UInteger),
                                         raceFid As UInteger) As Boolean
        If raceFid = 0UI Then Return True
        Return EquipResolver.ArmaMatchesRace(armaRaceFormID, additionalRaces, raceFid,
                                             _ctx.GetEffectiveArmorRaces(raceFid))
    End Function

    ''' <summary>True if an ARMO is wearable by <paramref name="raceFid"/> for the FormIdPicker race filter. An
    ''' ARMO qualifies iff at least one of its ArmorAddons ARMAs is race-compatible (<see cref="IsArmaRaceCompatible"/>)
    ''' — the PER-ARMA match, NOT <c>ARMO.RaceFormID</c>: a clothing ARMO commonly carries RNAM=HumanRace but is
    ''' worn by ghouls via a sub-ARMA's AdditionalRaces, so filtering by the ARMO's own race would wrongly hide it.
    ''' This mirrors the per-ARMA OR that <see cref="EquipResolver.BuildFootprint"/> / <see cref="GetArmoItemCandidates"/>
    ''' use to decide an ARMO is valid for a race (without their extra gender-mesh/skin-TXST constraint, which would
    ''' over-filter a generic Template picker). <paramref name="raceFid"/> = 0 → True (no filtering). The ARMO is
    ''' resolved through the draft-aware <see cref="NpcRenderContext.GetParsedArmo"/>. <paramref name="isFemale"/> is
    ''' accepted for parity with the candidate helpers; v1 gates on race only (per-ARMA race match is sufficient).</summary>
    Friend Function IsArmoRaceCompatible(armoFid As UInteger, raceFid As UInteger, isFemale As Boolean) As Boolean
        If raceFid = 0UI Then Return True
        Dim armo As Canon.IArmo
        Try
            ' EFECTIVA: pregunta si el MOTOR puede poner esta prenda en esa raza.
            armo = _ctx.GetParsedArmoEfectivo(armoFid)
        Catch
            Return False
        End Try
        If armo Is Nothing Then Return False
        For Each addon In Canon.CanonInterpretacion.LeerComplementos(armo)
            If IsArmaRaceCompatible(addon.ArmaFormID, raceFid) Then Return True
        Next
        Return False
    End Function










    Friend Enum SkinRegion
        Body = 0
        Hand = 1
    End Enum











    ' ApplyMaterialSwap lives in the shared ShapeMaterialOverrides module (in FO4_Base_Library)
    ' so it can be reused by the NPC ObjectTemplate / OMOD path. The generic material-resolution
    ' helpers (EnsureShapeMaterialResolved / TryLoadMaterialFromDictionary) now live in the lib's
    ' MaterialResolver module and are called directly from there, e.g.
    ' `ShapeMaterialOverrides.ApplyMaterialSwap(formID, shapes, _pluginManager, remap)` (ola 0c pto 17: one pass, its CNAM into `remap`).










    Private Sub TextBoxSearch_TextChanged(sender As Object, e As EventArgs) Handles TextBoxSearch.TextChanged
        _pendingTreeFilter = TextBoxSearch.Text
        SearchDebounceTimer.Stop()
        SearchDebounceTimer.Start()
    End Sub

    Private Sub SearchDebounceTimer_Tick(sender As Object, e As EventArgs) Handles SearchDebounceTimer.Tick
        SearchDebounceTimer.Stop()
        PopulateNPCTree(_pendingTreeFilter)
    End Sub

    ' ============================================================================================
    ' Advanced filter (facet terms live IN the search box; a modal dialog edits them)
    ' ============================================================================================

    ''' <summary>The facet resolver, created on first actual use. Deliberately NOT built at load: a
    ''' session that never types a facet token must not pay for it. Cleared by InvalidateAll on a
    ''' load-order change and by InvalidateNpcState after an NPC save.</summary>
    Private Function EnsureFilterIndex() As NpcFilterIndex
        If _filterIndex Is Nothing Then
            _filterIndex = New NpcFilterIndex(_pluginManager, _resHeadParts,
                                              Function(fid As UInteger) As NPC_Data
                                                  Dim npc As NPC_Data = Nothing
                                                  If _ctx IsNot Nothing AndAlso _ctx.NpcCache IsNot Nothing AndAlso
                                                     _ctx.NpcCache.TryGetValue(fid, npc) Then Return npc
                                                  Return Nothing
                                              End Function,
                                              AddressOf HojaDeListaPara)
        End If
        Return _filterIndex
    End Function

    ''' <summary>⛔ RONDA 3 (T3): el UNICO punto donde el render publica el estado mostrado de un host. Si el host es el
    ''' del preview principal (el que lee `ResolveLvlnPick_Friend`), la hoja en pantalla cambia para la raiz que SALE y
    ''' la que ENTRA: el filtro tira sus respuestas de esas dos raices (`NpcFilterIndex.InvalidarRaiz`). Sin esto la
    ''' cache del filtro congelaba la hoja del render anterior y contestaba distinto que el panel.</summary>
    Private Sub PublicarEstadoMostrado(host As NpcRenderHost, state As NPCVisualState)
        Dim anterior = host.LastRenderedState
        host.LastRenderedState = state
        ' «Hornear lo que se veia al editar» 2.3.1: what ANY host publishes of an NPC with a pending edit is its anchor (R4, «La ultima que vi»)
#If DEBUG Then
        ' mutant ancla-no-sigue-la-vista (EstadoAbGate --variant-guardar R4): the publication does not move the anchor
        If Not NpcGateMutant.Activo("ancla-no-sigue-la-vista") Then AnotarVista(state, host)
#Else
        AnotarVista(state, host)
#End If
        If host IsNot _renderHost Then Return
        If _filterIndex IsNot Nothing Then
            If anterior IsNot Nothing Then _filterIndex.InvalidarRaiz(anterior.RootNpcFormID)
            If state IsNot Nothing Then _filterIndex.InvalidarRaiz(state.RootNpcFormID)
        End If
        ' ⛔ RONDA 4 (rev-16): lo DEMAS que consulto la politica de hoja antes de esta publicacion, en la MISMA sede.
        ' (2) el nombre heredado de la raiz que sale y la que entra (y su etiqueta del arbol si cambio).
        If anterior IsNot Nothing Then RefrescarNombreHeredadoDe(anterior.RootNpcFormID)
        If state IsNot Nothing AndAlso (anterior Is Nothing OrElse anterior.RootNpcFormID <> state.RootNpcFormID) Then
            RefrescarNombreHeredadoDe(state.RootNpcFormID)
        End If
        ' (1) el panel de detalle: `LoadNPCOnDemandAsyncFromExisting` lo arma ANTES de `RenderCurrentStateAsync`, o sea con
        ' la hoja del estado ANTERIOR. Se re-arma aca SOLO si alguna hoja que el panel EFECTIVAMENTE uso (lo que devolvio la
        ' politica durante el armado) hoy da otra. ⛔ RONDA 5 (rev-20): antes se comparaba el estado crudo de la pantalla, y
        ' un NPC sin listas en su cadena --que no consulta la politica-- se re-armaba en cada publicacion.
        ' ⛔ RONDA 9 (15-sep): la comprobacion y el re-armado que dispara corren en UN ambito de armado, con la hoja ya
        ' publicada: la (raiz, lista) que `PanelUsoOtraHoja` consulta no se vuelve a consultar en el re-armado.
        If _panelNpc IsNot Nothing Then
            Dim abrio = AbrirAmbitoDeArmado()
            Try
                If PanelUsoOtraHoja() Then PopulateRecordDetails(_panelNpc, _panelTraitsYaResuelto)
            Finally
                CerrarAmbitoDeArmado(abrio)
            End Try
        End If
        ' (3) pre-S7 paso 6e: the bar's «Slot» / «Variant» / «Outfit variant» show the published state (propuesta §2.10.4: «los
        ' desplegables muestran lo que quedó»; «Al cambiar el List level el desplegable se rearma con el nivel nuevo»)
        RearmarVariant()
    End Sub

    ''' <summary>⛔ RONDA 5 (rev-20): True si alguna (raiz, lista) que la politica de hoja contesto durante el ultimo armado
    ''' del panel hoy contesta otra hoja. Un panel que no pidio ninguna hoja (NPC sin listas en su cadena) nunca.</summary>
    Private Function PanelUsoOtraHoja() As Boolean
        For Each kv In _panelHojasUsadas
            If HojaDelArmado(kv.Key.Raiz, kv.Key.Ranura, kv.Key.Lista) <> kv.Value Then Return True
        Next
        Return False
    End Function

    ''' <summary>El resolvedor de hoja que recibe el panel: la MISMA politica (`ResolveLvlnPick_Friend`), anotando cada
    ''' respuesta mientras se arma el panel (`_grabandoHojasDelPanel`).</summary>
    Private Function HojaDeListaParaElPanel(raizPedida As UInteger) As Func(Of NPC_TemplateCategory, UInteger, UInteger)
        Return Function(ranura As NPC_TemplateCategory, lista As UInteger) As UInteger
                   Dim hoja = HojaDelArmado(raizPedida, ranura, lista)
                   If _grabandoHojasDelPanel Then _panelHojasUsadas((raizPedida, ranura, lista)) = hoja
                   Return hoja
               End Function
    End Function

    ''' <summary>⛔⛔ RONDA 9 (decision del usuario, 15-sep): LA MEMORIA de la politica de hoja durante UN armado del panel.
    ''' <para>Sede unica de la consulta del panel (`HojaDeListaParaElPanel` y `PanelUsoOtraHoja`): dentro de un ambito de
    ''' armado, la primera consulta de (raiz, lista) va a <see cref="ResolveLvlnPick_Friend"/> y las siguientes devuelven esa
    ''' misma respuesta. Fuera de un ambito, la politica directa, como antes.</para>
    ''' <para>Exacta por el ALCANCE, no por una clave mas ancha: lo unico que la politica lee y que cambia en la sesion es el
    ''' estado publicado (`PublicarEstadoMostrado`) y las ediciones de records, y ninguna de las dos puede ocurrir dentro de un
    ''' ambito: el armado corre de un tiron en el hilo de la UI (`PopulateRecordDetails` se re-invoca ahi) y el ambito de la
    ''' publicacion se abre DESPUES de asignar `LastRenderedState`. Por eso la memoria se descarta al cerrar el ambito: una
    ''' que sobreviviera contestaria la hoja de un estado ya reemplazado (testigo `EstadoAbGate --memoria-hoja` (c)).</para>
    ''' <para>No cambia que hoja se elige: es la misma funcion con los mismos argumentos, llamada una vez en vez de N.</para></summary>
    Private Function HojaDelArmado(raiz As UInteger, ranura As NPC_TemplateCategory, lista As UInteger) As UInteger
#If DEBUG Then
        If MemoriaDeHojaApagadaParaArnes Then ContarConsultaDelPanelParaArnes(raiz, ranura, lista) : Return ResolveLvlnPick_Friend(raiz, ranura, lista)
#End If
        If _profundidadDeArmado = 0 OrElse _memoriaDeHojaDelArmado Is Nothing Then
#If DEBUG Then
            ContarConsultaDelPanelParaArnes(raiz, ranura, lista)
#End If
            Return ResolveLvlnPick_Friend(raiz, ranura, lista)
        End If
        Dim hoja As UInteger
        If _memoriaDeHojaDelArmado.TryGetValue((raiz, ranura, lista), hoja) Then Return hoja
#If DEBUG Then
        ContarConsultaDelPanelParaArnes(raiz, ranura, lista)
#End If
        hoja = ResolveLvlnPick_Friend(raiz, ranura, lista)
        _memoriaDeHojaDelArmado((raiz, ranura, lista)) = hoja
        Return hoja
    End Function

    ''' <summary>RONDA 9: abre un ambito de armado. Solo el mas externo crea la memoria (un re-armado dentro de la
    ''' publicacion comparte la de la publicacion). Devuelve True si este llamado es el mas externo.</summary>
    Private Function AbrirAmbitoDeArmado() As Boolean
        _profundidadDeArmado += 1
        If _profundidadDeArmado > 1 Then Return False
        If _memoriaDeHojaDelArmado Is Nothing Then _memoriaDeHojaDelArmado = New Dictionary(Of (Raiz As UInteger, Ranura As NPC_TemplateCategory, Lista As UInteger), UInteger)()
#If DEBUG Then
        AmbitoDeArmadoParaArnes?.Invoke(True)
#End If
        Return True
    End Function

    ''' <summary>RONDA 9: cierra el ambito; el mas externo DESCARTA la memoria.</summary>
    Private Sub CerrarAmbitoDeArmado(abrio As Boolean)
        _profundidadDeArmado -= 1
        If Not abrio Then Return
#If DEBUG Then
        AmbitoDeArmadoParaArnes?.Invoke(False)
#End If
        _memoriaDeHojaDelArmado = Nothing
    End Sub

#If DEBUG Then
    ''' <summary>Costura de arnes (rev-29): cuenta, por (raiz, ranura, lista) (pre-S7 paso 6d: la clave de la politica, rv6-09), las
    ''' consultas del PANEL que llegan a la politica (las que la memoria no contesta). Nothing en produccion: la app no la asigna ni la lee.</summary>
    Friend ConsultasDelPanelALaPoliticaParaArnes As Dictionary(Of (Raiz As UInteger, Ranura As NPC_TemplateCategory, Lista As UInteger), Integer) = Nothing
#End If

#If DEBUG Then
    Private Sub ContarConsultaDelPanelParaArnes(raiz As UInteger, ranura As NPC_TemplateCategory, lista As UInteger)
        Dim d = ConsultasDelPanelALaPoliticaParaArnes
        If d Is Nothing Then Return
        Dim n As Integer
        d.TryGetValue((raiz, ranura, lista), n)
        d((raiz, ranura, lista)) = n + 1
    End Sub
#End If

    Private _memoriaDeHojaDelArmado As Dictionary(Of (Raiz As UInteger, Ranura As NPC_TemplateCategory, Lista As UInteger), UInteger) = Nothing
    Private _profundidadDeArmado As Integer = 0
#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 9): True = el armado consulta la politica directa en cada pedido (la app de la
    ''' ronda 8). Solo la prende un arnes (`EstadoAbGate --memoria-hoja` / `--costo-panel`) para comparar; la app no.</summary>
    Friend MemoriaDeHojaApagadaParaArnes As Boolean = False
#End If
#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 9): se invoca al abrir (True) y al cerrar (False) el ambito de armado MAS EXTERNO.
    ''' Solo la engancha un arnes para contar consultas por ambito; la app la deja en Nothing.</summary>
    Friend AmbitoDeArmadoParaArnes As Action(Of Boolean) = Nothing
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 9): lo que el CONTROL del panel muestra, aplanado en preorden (profundidad, Tag
    ''' y texto de cada nodo), con el titulo del panel como primera linea.</summary>
    Friend Function PanelMostradoAplanadoParaArnes() As List(Of String)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        Dim filas As New List(Of String) From {"TITULO " & LabelRecordTitle.Text}
        Dim pila As New Stack(Of (Nodo As TreeNode, Nivel As Integer))()
        For k = TreeViewRecordDetails.Nodes.Count - 1 To 0 Step -1
            pila.Push((TreeViewRecordDetails.Nodes(k), 0))
        Next
        While pila.Count > 0
            Dim e = pila.Pop()
            Dim tag = If(e.Nodo.Tag Is Nothing, "-", CUInt(e.Nodo.Tag).ToString("X8"))
            filas.Add($"{e.Nivel}|{tag}|{e.Nodo.Text}")
            For k = e.Nodo.Nodes.Count - 1 To 0 Step -1
                pila.Push((e.Nodo.Nodes(k), e.Nivel + 1))
            Next
        End While
        Return filas
    End Function
#End If

    ''' <summary>El NPC y el modo con los que se armo el panel por ultima vez, y las hojas que la politica le devolvio.</summary>
    Private _panelNpc As NPC_Data = Nothing
    Private _panelTraitsYaResuelto As Boolean = False
    Private ReadOnly _panelHojasUsadas As New Dictionary(Of (Raiz As UInteger, Ranura As NPC_TemplateCategory, Lista As UInteger), UInteger)
    Private _grabandoHojasDelPanel As Boolean = False
#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 5, rev-20): cuantas veces se armo el panel (lo cuenta `PopulateRecordDetails`).</summary>
    Friend ReadOnly Property ArmadosDelPanelParaArnes As Integer
        Get
            EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
            Return _armadosDelPanel
        End Get
    End Property
#End If
    Private _armadosDelPanel As Integer = 0

    ''' <summary>⛔ RONDA 4 (rev-16): rehace la entrada de <see cref="_nombresHeredados"/> de la raiz y, si el nombre
    ''' efectivo cambio, los caches derivados y la etiqueta de sus filas del arbol.</summary>
    Private Sub RefrescarNombreHeredadoDe(raiz As UInteger)
        If raiz = 0UI OrElse _allNPCs Is Nothing Then Return
        Dim npc As NPC_Data = Nothing
        If _ctx Is Nothing OrElse _ctx.NpcCache Is Nothing OrElse Not _ctx.NpcCache.TryGetValue(raiz, npc) Then
            npc = _allNPCs.FirstOrDefault(Function(n) n IsNot Nothing AndAlso n.FormID = raiz)
        End If
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return
        Dim antes = NombreEfectivo(npc)
        ResolverNombreHeredado(npc, LectorDeLaSesion(), NpcTemplateHelpers.FirmaDeRecord(_pluginManager))
        If String.Equals(antes, NombreEfectivo(npc), StringComparison.Ordinal) Then Return
        ' ⛔ RONDA 5 (rev-20): el refresco NO REORDENA. `RefrescarCachesDerivados` resiembra la clave de orden y ordena
        ' `_allNPCs`, y aca nadie repuebla el arbol: la lista quedaba en un orden y el arbol en otro. Se rehacen solo el
        ' texto buscable y la etiqueta; la clave de orden (y con ella el orden de `_allNPCs` y del arbol) queda la de la
        ' carga, en sincronia, hasta el proximo repoblado completo.
        ' ⛔ RONDA 6 (rev-20 resto): por la SEDE (`RefrescarCachesDerivados` sin resembrar la clave), no con sus lineas copiadas.
        RefrescarCachesDerivados(npc, ordenarAhora:=False, resembrarClaveDeOrden:=False)
        Dim etiqueta = EtiquetaDeNpc(npc)
        Dim modelo = If(TreeViewNPCs Is Nothing, Nothing, TreeViewNPCs.Modelo)
        If modelo Is Nothing Then Return
        Dim clave = $"NPC_{raiz:X8}"
        Dim pila As New Stack(Of FilaDeArbol)(modelo.Raices)
        While pila.Count > 0
            Dim f = pila.Pop()
            If String.Equals(f.Clave, clave, StringComparison.Ordinal) Then f.Texto = etiqueta
            For Each h In f.Hijos
                pila.Push(h)
            Next
        End While
        TreeViewNPCs.Invalidate()
    End Sub

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (rev-16): el panel por la MISMA `PopulateRecordDetails` de la app.</summary>
    Friend Sub PoblarPanelParaArnes(npc As NPC_Data)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.PoblarPanelParaArnes")
        PopulateRecordDetails(npc)
    End Sub
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (rev-16): lo que el CONTROL del panel muestra — el FormID que nombra el encabezado
    ''' de la seccion (Tag del nodo; 0 = propia), por el prefijo de su texto. -1 si la seccion no esta.</summary>
    Friend Function FuenteEnElPanelMostradoParaArnes(prefijo As String) As Long
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        For Each tn As TreeNode In TreeViewRecordDetails.Nodes
            If tn.Text.StartsWith(prefijo, StringComparison.Ordinal) Then
                Return If(tn.Tag Is Nothing, 0L, CLng(CUInt(tn.Tag)))
            End If
        Next
        Return -1L
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 6, rev-20 resto): los pasos de la CARGA sobre <paramref name="npcs"/> que dejan
    ''' la lista y el arbol en sincronia: nombres heredados (`ResolveInheritedFullNames`), los caches derivados de cada uno
    ''' por su sede (`RefrescarCachesDerivados`, sin ordenar de a uno), UN `OrdenarNpcs` y las filas del arbol en el orden
    ''' de `_allNPCs` (lo que hace `PopulateNPCTree` dentro de un grupo: `GroupBy` conserva el orden de la fuente).</summary>
    Friend Sub SembrarCargaParaArnes(npcs As IEnumerable(Of NPC_Data))
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.SembrarCargaParaArnes")
        _allNPCs = New List(Of NPC_Data)(npcs)
        SembrarCacheConLaCarga()
        ResolveInheritedFullNames()
        For Each n In _allNPCs
            RefrescarCachesDerivados(n, ordenarAhora:=False)
        Next
        OrdenarNpcs()
        Dim modelo = TreeViewNPCs.Modelo
        modelo.Limpiar()
        For Each n In _allNPCs
            modelo.AgregarRaiz(New FilaDeArbol(TipoDeFila.Npc, $"NPC_{n.FormID:X8}", EtiquetaDeNpc(n), 1, n))
        Next
        modelo.Aplanar()
    End Sub
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 6): los FormID de `_allNPCs` en su orden, y los de las filas NPC del arbol en el suyo.</summary>
    Friend Function OrdenDeListaYArbolParaArnes() As (Lista As List(Of UInteger), Arbol As List(Of UInteger))
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.OrdenDeListaYArbolParaArnes")
        Dim lista = _allNPCs.Where(Function(n) n IsNot Nothing).Select(Function(n) n.FormID).ToList()
        Dim arbol As New List(Of UInteger)
        Dim modelo = If(TreeViewNPCs Is Nothing, Nothing, TreeViewNPCs.Modelo)
        If modelo IsNot Nothing Then
            For Each f In modelo.Raices
                Dim n = TryCast(f.Tag, NPC_Data)
                If n IsNot Nothing Then arbol.Add(n.FormID)
            Next
        End If
        Return (lista, arbol)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (rev-16): la etiqueta de la fila del NPC en el modelo del arbol (Nothing si no hay).</summary>
    Friend Function EtiquetaEnElArbolParaArnes(fid As UInteger) As String
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        Dim modelo = If(TreeViewNPCs Is Nothing, Nothing, TreeViewNPCs.Modelo)
        Dim f = If(modelo Is Nothing, Nothing, modelo.PorClave($"NPC_{fid:X8}"))
        Return If(f Is Nothing, Nothing, f.Texto)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (1-oct-2026): la etiqueta que el arbol le pone a la fila de este NPC (`EtiquetaDeNpc`, la
    ''' del cache), sin necesitar el modelo poblado.</summary>
    Friend Function EtiquetaDeLaFilaParaArnes(npc As NPC_Data) As String
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.EtiquetaDeLaFilaParaArnes")
        Return EtiquetaDeNpc(npc)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (1-oct-2026): las LVLN finales de la seccion 2 (`_finalLVLNFormIDs`).</summary>
    Friend Function LvlnFinalesParaArnes() As List(Of UInteger)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.LvlnFinalesParaArnes")
        Return New List(Of UInteger)(_finalLVLNFormIDs)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (1-oct-2026): las hojas que la seccion 2 cuelga de una LVLN (`_lvlnLeavesCache`), o
    ''' Nothing si no tiene entrada.</summary>
    Friend Function HojasDeSeccion2ParaArnes(lvlnFormID As UInteger) As List(Of UInteger)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.HojasDeSeccion2ParaArnes")
        Dim hs As List(Of UInteger) = Nothing
        Return If(_lvlnLeavesCache.TryGetValue(lvlnFormID, hs), hs, Nothing)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (1-oct-2026, rev-NM-13): la poblacion "en el juego" (`_npcsInGameWorld`): ACHR colocados
    ''' mas las hojas de toda LVLN. La leen la seccion 1 (`IsTemplateOnly`, categorias Unused/Template).</summary>
    Friend Function PoblacionEnElJuegoParaArnes() As HashSet(Of UInteger)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.PoblacionEnElJuegoParaArnes")
        Return New HashSet(Of UInteger)(_npcsInGameWorld)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 11, aud-02): lo que contesta el BUSCADOR del arbol para este NPC y este texto, por
    ''' la MISMA funcion del repoblado (`MatchesNpcFilter`, sin arista de dependencias).</summary>
    Friend Function CoincideConElBuscadorParaArnes(npc As NPC_Data, texto As String) As Boolean
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.CoincideConElBuscadorParaArnes")
        Return MatchesNpcFilter(npc, Nothing, texto)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (T3): publica un estado mostrado en el preview principal por la MISMA
    ''' <see cref="PublicarEstadoMostrado"/> del render. Un MainForm de arnes no tiene preview: se le arma un host sin
    ''' control (el ctor de `NpcRenderHost` solo guarda la referencia).</summary>
    Friend Sub PublicarEstadoMostradoParaArnes(state As NPCVisualState)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.PublicarEstadoMostradoParaArnes")
        If _renderHost Is Nothing Then _renderHost = New NpcRenderHost(Nothing)
        PublicarEstadoMostrado(_renderHost, state)
    End Sub
#End If

#If DEBUG Then
    ''' <summary>Costura de arnes («hornear lo que se veia al editar», EstadoAbGate --variant-guardar): the mark the editor doors put after an
    ''' edit (<see cref="MarkNpcDirty"/> with the main view, MainForm.vb Load LooksMenu / Paste Look / Edit Outfit ...).</summary>
    Friend Sub MarcarPendienteParaArnes(fid As UInteger)
        EsperarLaCargaParaArnes()
        If _renderHost Is Nothing Then _renderHost = New NpcRenderHost(Nothing)
        MarkNpcDirty(fid, _renderHost)
    End Sub

    ''' <summary>Costura de arnes: whether <paramref name="fid"/> has an anchor (2.2).</summary>
    Friend Function TieneAnclaParaArnes(fid As UInteger) As Boolean
        Return AnclaDe(fid) IsNot Nothing
    End Function

    ''' <summary>Costura de arnes (hl-07): the NPC has a row in the .bssliders sidecar (what the Save leaves for it), so the Reset keeps it pending.</summary>
    Friend Sub MarcarConSidecarParaArnes(fid As UInteger)
        _sidecarBackedNpcs.Add(fid)
    End Sub

    ''' <summary>Costura de arnes (2.6): ONE load of <paramref name="npc"/> on the main view as the load of <paramref name="carga"/> makes it - the
    ''' same <see cref="AnclaDeLaCarga"/> and <see cref="ResolverLaCarga"/> -, its state and outfit installed (CurrentBaseState, the entries,
    ''' the combo) and published by the production seat (<see cref="PublicarEstadoMostrado"/>); only the drawing is missing (no preview).</summary>
    Friend Function CargaParaArnes(npc As NPC_Data, carga As TipoDeCarga, Optional pinElegido As NpcStateResolver.LeveledLeafPin = Nothing,
                                   Optional gesto As NpcStateResolver.GestoDeLista = Nothing) As (Estado As NPCVisualState, Anclada As Boolean)
        EsperarLaCargaParaArnes()
        If _renderHost Is Nothing Then _renderHost = New NpcRenderHost(Nothing)
        Dim a = AnclaDeLaCarga(npc.FormID, _renderHost, carga, pinElegido)
        Dim r = ResolverLaCarga(npc, _renderHost, a, gesto)
        If r.Estado Is Nothing Then Return (Nothing, a.Anclada)
        _renderHost.CurrentBaseState = r.Estado
        _currentOutfitEntries = r.Atuendo.Entradas
        If r.Atuendo.Reconstruidas Then OlvidarRespaldoDeRealizacion()
        PopulateOutfitCombo(r.Atuendo.Indice)
        PublicarEstadoMostrado(_renderHost, r.Estado)
        Return (r.Estado, a.Anclada)
    End Function

    ''' <summary>Costura de arnes (hli-02): the entry <paramref name="indice"/> chosen in the main view's outfit combo, and the repaint's publication (the
    ''' render of ComboBoxOutfit_SelectedIndexChanged publishes the same state with the new entry).</summary>
    Friend Sub ElegirEntradaDeAtuendoParaArnes(indice As Integer)
        If _renderHost?.LastRenderedState Is Nothing Then Return
        _suppressOutfitComboEvent = True
        ComboBoxOutfit.SelectedIndex = indice
        _suppressOutfitComboEvent = False
        PublicarEstadoMostrado(_renderHost, _renderHost.LastRenderedState)
    End Sub

    ''' <summary>Costura de arnes (hli-02): an editor's host (Edit Face / Edit Body / the outfit picker are born like this: a host of their own, with its
    ''' entries and no combo) publishes <paramref name="state"/> by the production seat.</summary>
    Friend Sub PublicarEnUnEditorParaArnes(state As NPCVisualState, entradas As List(Of OutfitComboEntry))
        Dim h As New NpcRenderHost(Nothing) With {.CurrentBaseState = state, .OutfitEntries = entradas}
        PublicarEstadoMostrado(h, state)
    End Sub

    ''' <summary>Costura de arnes: the outfit the main view shows of <paramref name="raiz"/> (<see cref="AtuendoMostrado"/>), or Nothing.</summary>
    Friend Function AtuendoEnPantallaParaArnes(raiz As UInteger) As AtuendoEnPantalla
        If _renderHost Is Nothing Then Return Nothing
        Return AtuendoMostrado(raiz, _renderHost)
    End Function
#End If

#If DEBUG Then
    ''' <summary>pre-S7 paso 6e, costura de arnes (EstadoAbGate --variant): what the bar's «Slot» / «Variant» / «Outfit variant» show now
    ''' (the model RearmarVariant built from the published state).</summary>
    Friend ReadOnly Property ModeloDeVariantParaArnes As ModeloDeVariant
        Get
            Return _modeloDeVariant
        End Get
    End Property
    ''' <summary>pre-S7 paso 6e, costura de arnes: the tree's multi-selection as TreeViewNPCs_SeleccionCambiada derives it (the FormID of the
    ''' selected NPC rows), then the bar re-armed as there.</summary>
    Friend Sub SeleccionarNpcsParaArnes(fids As IEnumerable(Of UInteger))
        _selectedNpcFormIDs.Clear()
        _selectedNpcFormIDs.UnionWith(fids)
        RearmarVariant()
    End Sub
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (T3): deja el MainForm de arnes como estaba (sin preview).</summary>
    Friend Sub QuitarPreviewDeArnes()
        _renderHost = Nothing
    End Sub
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (T2/T3): la fuente de la categoria que contesta el FILTRO avanzado, por el mismo
    ''' `EnsureFilterIndex` de la app.</summary>
    Friend Function FuenteDelFiltroParaArnes(npc As NPC_Data, category As NPC_TemplateCategory) As UInteger
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.FuenteDelFiltroParaArnes")
        Return EnsureFilterIndex().FuenteParaArnes(npc, category)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (T2/T3): la fuente de la seccion que muestra el PANEL de detalle.</summary>
    Friend Function FuenteDelPanelParaArnes(npc As NPC_Data, category As NPC_TemplateCategory) As UInteger
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.FuenteDelPanelParaArnes")
        Return _detailsTree.ResolverFuenteDeSeccion(npc, category).FormID
    End Function
#End If

    ''' <summary>Open the advanced editor on whatever is in the box, and write back what it composes.
    ''' The dialog holds no state of its own: it parses the box on open and returns a query string, so
    ''' the box stays the single, visible source of truth for the whole filter. Opening it reads
    ''' NOTHING from the load order — it is pure text editing.</summary>
    Private Sub ButtonAdvanced_Click(sender As Object, e As EventArgs) Handles ButtonAdvanced.Click
        Using dlg As New NpcFilterAdvanced_Form()
            dlg.QueryText = TextBoxSearch.Text
            If dlg.ShowDialog(Me) <> DialogResult.OK Then Return
            If Not String.Equals(dlg.QueryText, TextBoxSearch.Text, StringComparison.Ordinal) Then
                TextBoxSearch.Text = dlg.QueryText   ' fires TextChanged -> debounce -> repopulate
            End If
        End Using
    End Sub

    ''' <summary>Drop every facet token and the `templates:` mode, KEEPING the free text: clearing the
    ''' advanced part must never wipe what the user typed. A no-op when there is nothing advanced on,
    ''' which is why the button can just stay enabled instead of appearing and disappearing.</summary>
    Private Sub ButtonClearAdvanced_Click(sender As Object, e As EventArgs) Handles ButtonClearAdvanced.Click
        Dim cleared = NpcFilterQuery.Parse(TextBoxSearch.Text).WithoutFacets()
        If Not String.Equals(cleared, TextBoxSearch.Text, StringComparison.Ordinal) Then TextBoxSearch.Text = cleared
    End Sub

    ''' <summary>"Only changed" tree filter toggle: rebuild the tree restricted to dirty NPCs (when
    ''' ticked) or back to the full set, in both cases honoring the current text filter.</summary>
    Private Sub CheckBoxOnlyChanged_CheckedChanged(sender As Object, e As EventArgs) Handles CheckBoxOnlyChanged.CheckedChanged
        PopulateNPCTree(_pendingTreeFilter)
    End Sub

    ''' <summary>Section 1 category filter toggles (Unique faces / Generic / Template bases / Unused):
    ''' rebuild the tree honoring the current text filter. Additive union — see NpcMatchesCategoryFilter.</summary>
    Private Sub CategoryFilter_CheckedChanged(sender As Object, e As EventArgs) _
            Handles CheckBoxCatUnique.CheckedChanged, CheckBoxCatGeneric.CheckedChanged,
                    CheckBoxCatTemplate.CheckedChanged, CheckBoxCatUnused.CheckedChanged
        PopulateNPCTree(_pendingTreeFilter)
    End Sub

    Private Sub SetStatus(text As String)
        If InvokeRequired Then
            BeginInvoke(Sub() SetStatus(text))
            Return
        End If
        ToolStripStatusLabel1.Text = text
    End Sub

#Region "Record Details Panel"

    ''' <summary>
    ''' Repuebla el árbol de detalle con el NPC seleccionado. La LEY de qué se muestra vive en
    ''' <see cref="RecordDetailsTree"/>; acá quedan el encabezado del panel y el volcado a controles.
    ''' </summary>
    Private Sub PopulateRecordDetails(npc As NPC_Data, Optional traitsYaResuelto As Boolean = False)
        If InvokeRequired Then
            Invoke(Sub()
                UniversoDeLaCarga.Tocado("(lambda en MainForm.PopulateRecordDetails MainForm.vb:9795)")
                PopulateRecordDetails(npc, traitsYaResuelto)
            End Sub)
            Return
        End If

        If npc Is Nothing Then
            ' ⛔ Y EL TÍTULO TAMBIÉN. Se escribía unas líneas más abajo, DESPUÉS de este guard, así que al
            ' entrar acá quedaba el encabezado del NPC anterior sobre un árbol de detalles VACÍO:
            ' "Fulano [Mod.esp] FormID:0001A2B3" y cero nodos debajo. Se repone el baseline que fija el
            ' Designer, no la cadena vacía: el label es una banda de 24 px con `BackColor = ControlDark`
            ' y dejarla muda es una franja oscura sin explicación.
            LabelRecordTitle.Text = "  Record Details"
            RecordDetailsTree.Volcar(TreeViewRecordDetails, Nothing)
            _panelNpc = Nothing
            Return
        End If

        ' ⛔ RONDA 4 (rev-16): se anota con que hoja en pantalla se armo, ANTES de armar. `PublicarEstadoMostrado` lo
        ' compara con la publicada y re-arma si difiere (sede unica del refresco).
        _panelNpc = npc
        _panelTraitsYaResuelto = traitsYaResuelto
        ' ⛔ RONDA 5 (rev-20): se graban las hojas que la politica devuelve DURANTE el armado, no el estado de la pantalla.
        _armadosDelPanel += 1
        _panelHojasUsadas.Clear()
        Dim detalle As (Nodos As List(Of DetalleNodo), Titulo As String)
        _grabandoHojasDelPanel = True
        ' ⛔ RONDA 9: el armado es UN ambito: la memoria de la politica de hoja nace aca y se descarta al terminar
        ' (`HojaDelArmado`). Dentro del ambito de una publicacion se usa el de afuera.
        Dim abrio = AbrirAmbitoDeArmado()
        Try
            detalle = ArmarDetalle(npc, traitsYaResuelto)
        Finally
            CerrarAmbitoDeArmado(abrio)
            _grabandoHojasDelPanel = False
        End Try
        LabelRecordTitle.Text = detalle.Titulo
        RecordDetailsTree.Volcar(TreeViewRecordDetails, detalle.Nodos)
    End Sub

    ''' <summary>⛔ R2 (ronda 2): el arbol del panel Y su titulo, en UN paso. El titulo usaba `TextoDeNpc`, o sea el
    ''' nombre heredado calculado AL CARGAR, mientras el renglon «Full Name» sale del record efectivo que el panel arma
    ''' con la hoja de ESTE momento: podian decir dos nombres distintos para el mismo NPC. Ahora el titulo lee el
    ''' mismo FULL que el renglon (`RecordDetailsTree.NombreDelEfectivo`).</summary>
    Private Function ArmarDetalle(npc As NPC_Data, traitsYaResuelto As Boolean) As (Nodos As List(Of DetalleNodo), Titulo As String)
        Dim nodos = _detailsTree.Construir(npc, traitsYaResuelto)
        Dim nombre = _detailsTree.NombreDelEfectivo
        Dim texto = If(nombre <> "", $"{nombre} [{npc.EditorID}]", npc.EditorID)
        Return (nodos, $"  {texto} [{npc.PluginName}] FormID:{npc.FormID:X8}")
    End Function

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (R2): el detalle y el titulo EXACTOS de `PopulateRecordDetails`, sin controles.</summary>
    Friend Function DetalleYTituloParaArnes(npc As NPC_Data) As (Nodos As List(Of DetalleNodo), Titulo As String)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.DetalleYTituloParaArnes")
        Return ArmarDetalle(npc, False)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (R2): corre `ResolveInheritedFullNames` -- la MISMA funcion de la carga-- sobre
    ''' los NPC dados. Un MainForm de arnes no pasa por `ParseAllNPCs`, asi que sin esto el nombre del arbol no existe.</summary>
    Friend Sub ResolverNombresHeredadosParaArnes(npcs As IEnumerable(Of NPC_Data))
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.ResolverNombresHeredadosParaArnes")
        _allNPCs = New List(Of NPC_Data)(npcs)
        SembrarCacheConLaCarga()
        ResolveInheritedFullNames()
    End Sub
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 12, rev-32): la instancia que `_allNPCs` tiene para un FormID (Nothing = no esta).</summary>
    Friend Function InstanciaDeLaListaParaArnes(fid As UInteger) As NPC_Data
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.InstanciaDeLaListaParaArnes")
        Return _allNPCs.FirstOrDefault(Function(n) n IsNot Nothing AndAlso n.FormID = fid)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 12, rev-32): la marca de "cambiado" de un NPC (lo que Reset lee y escribe).</summary>
    Friend Function EstaSucioParaArnes(fid As UInteger) As Boolean
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        Return _dirtyNpcs.Contains(fid)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 12, rev-33): la CARGA de NPC de la app (`ParseAllNPCs`, entera) y el desglose que
    ''' deja para el texto de estado (`_tiemposDeCarga`, el de "names … ms").</summary>
    Friend Function CargarNpcsComoLaAppParaArnes() As String
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.CargarNpcsComoLaAppParaArnes")
        ParseAllNPCs()
        Return _tiemposDeCarga
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 12, rev-33): cronometra UNA corrida de la sede del refresco de la sesion
    ''' (`RefrescarSesionTrasCambioDeRecords`, lo que se agrego por OK del editor) y UNA del refresco completo del commit del
    ''' NPC Editor (`RefrescarArbolTrasEditarNpc`: sede + derivados + repoblado + foco), sobre el NPC dado. En ms.</summary>
    Friend Function CronometrarRefrescoDelEditorParaArnes(npc As NPC_Data) As (SedeMs As Double, CommitMs As Double)
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.CronometrarRefrescoDelEditorParaArnes")
        Dim sw = System.Diagnostics.Stopwatch.StartNew()
        RefrescarSesionTrasCambioDeRecords(npc)
        Dim sede = sw.Elapsed.TotalMilliseconds
        sw.Restart()
        RefrescarArbolTrasEditarNpc(npc, npc.FormID)
        Dim commit = sw.Elapsed.TotalMilliseconds
        Return (sede, commit)
    End Function
#End If

    ''' <summary>Doble click en un renglón del detalle: si nombra un NPC_ o una LVLN, el árbol de la
    ''' izquierda salta a esa fila.
    '''
    ''' <para>De ahí sale lo de las plantillas: «Base Template (TPLT)», cada «TPTA[...]», el
    ''' «(inherited from X)» de cada sección y el CSCR de sonidos nombran un actor, y hasta ahora
    ''' llegar a él era buscarlo a mano en la lista. Quién es navegable lo decide el TIPO del record
    ''' apuntado, no el renglón: el árbol de NPC tiene filas de NPC_ y de LVLN y nada más.</para>
    '''
    ''' <para>⛔ El «no está en el árbol» se DICE. Con un filtro puesto o con «Only changed» tildado, el
    ''' NPC puede existir en el orden de carga y no tener fila; sin aviso, el doble click parecería roto.</para></summary>
    Private Sub TreeViewRecordDetails_NodeMouseDoubleClick(sender As Object, e As TreeNodeMouseClickEventArgs) _
            Handles TreeViewRecordDetails.NodeMouseDoubleClick
        If e.Node Is Nothing OrElse Not (TypeOf e.Node.Tag Is UInteger) Then Return
        Dim fid = CUInt(e.Node.Tag)
        If fid = 0UI Then Return

        Dim rec = _pluginManager.GetRecord(fid)
        If rec Is Nothing Then Return

        Dim clave As String
        Select Case rec.Header.Signature
            Case "NPC_" : clave = $"NPC_{fid:X8}"
            Case "LVLN" : clave = $"LVLN_{fid:X8}"
            Case Else : Return
        End Select

        If TreeViewNPCs.EnfocarClave(clave) Then
            SetStatus($"Jumped to {NpcManagerFormat.DescribeRecord(rec)}")
            TreeViewNPCs.Focus()
            Return
        End If
        SetStatus($"{NpcManagerFormat.DescribeRecord(rec)} is not in the tree right now — clear the search filter or untick 'Only changed'.")
    End Sub

    ' ⛔ Aca vivia `ResolveSectionSource`, el envoltorio del caminante del panel que usaba el editor de cuerpo para
    ' sembrar la altura. Su unico llamador paso a leer la base del estado dibujado (punto 16).

    ''' <summary>Nombre legible de un record por FormID. Mismo envoltorio: lo consume EditFace_Form.</summary>
    Private Function DescribeFormID(formID As UInteger) As String
        Return _detailsTree.DescribirFormID(formID)
    End Function

#End Region

    Private Sub MainForm_FormClosing(sender As Object, e As FormClosingEventArgs) Handles MyBase.FormClosing
        ' Persist UI-level config BEFORE teardown. Los rigs de luces (uno por juego) viven en el
        ' Config_App compartido (los escribe en memoria LightRigForm); RenderGore es NPC-only y vive
        ' en NPC_Config.
        NPC_Config.Current.RenderGore = CheckBoxRenderGore.Checked
        NPC_Config.Current.ShowCatUnique = CheckBoxCatUnique.Checked
        NPC_Config.Current.ShowCatGeneric = CheckBoxCatGeneric.Checked
        NPC_Config.Current.ShowCatTemplate = CheckBoxCatTemplate.Checked
        NPC_Config.Current.ShowCatUnused = CheckBoxCatUnused.Checked
        CaptureMainWindowBounds()
        Config_App.SaveConfig()
        NPC_Config.SaveConfig()

        ' Quiesce the render loop FIRST so the safety-repaint heartbeat cannot drain
        ' a paint while the host disposes its GL caches (TintGpuCache, PristineDiffusePixels).
        ' Same rationale as EditFace_Form / EditBody_Form.
        ' The one release of the preview (PreviewControl.Release, ola 7g round 2b): quiesced, then the host (its GL caches)
        ' with the context alive, then the control.
        PreviewControl.Release(_previewControl, Sub()
                                       Dim h = _renderHost
                                       _renderHost = Nothing
                                       h?.Dispose()
                                   End Sub)

        If _dirtyNodeFont IsNot Nothing Then
            _dirtyNodeFont.Dispose()
            _dirtyNodeFont = Nothing
        End If

        If _deleteNodeFont IsNot Nothing Then
            _deleteNodeFont.Dispose()
            _deleteNodeFont = Nothing
        End If

        Try
            _selectionDebounceTimer.Stop()
            _selectionDebounceTimer.Dispose()
        Catch
        End Try

    End Sub

    Private Sub PanelNpcList_Paint(sender As Object, e As PaintEventArgs) Handles PanelNpcList.Paint

    End Sub

#Region "Editor actions — Load LooksMenu"

    ''' <summary>Per-NPC overlay applied on top of the resolver chain. Keyed by the FormID of the
    ''' NPC the user selected (NOT the model/traits template source — we do NOT mutate templates,
    ''' so other NPCs that share the same template stay untouched). The resolver consults this
    ''' dict at the points where it would otherwise read from the NPC_Data and prefers preset
    ''' values when present.</summary>
    Private ReadOnly _appliedPresets As New Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset)

    ''' <summary>NPC-record scalar/list overrides authored in the NPC Editor (Name/ACBS/identity FormIDs/
    ''' keywords/factions/inventory/OBTS), keyed by NPC global FormID. Mirror of <see cref="_appliedPresets"/>
    ''' for the record fields the LooksMenu overlay does NOT carry. Consulted at Save time via the
    ''' <see cref="NpcOverrideSaver.SaveContext.MaterializarCategorias"/> y
    ''' <see cref="NpcOverrideSaver.SaveContext.AplicarEscalares"/> delegates (los escalares se aplican DESPUÉS
    ''' del overlay, así que la edición gana por llegar última). Cleared per-NPC after a successful Save (the
    ''' values are now in the saved plugin).</summary>
    Private ReadOnly _npcRecordOverrides As New Dictionary(Of UInteger, NpcRecordOverride)

    ''' <summary>NPCs the user has changed this session — drives the bold rendering in
    ''' <see cref="TreeViewNPCs_PintarFila"/>. Set on each editor commit (Load LM / Edit Face /
    ''' Edit Body / Edit Outfit / Paste) and on the context-menu "Mark as changed"; cleared on a
    ''' successful Save of that NPC and on context-menu "Reset". Deliberately decoupled from
    ''' <see cref="_appliedPresets"/> emptiness: after Save the overlay keeps non-ESP fields
    ''' (BodyMorphs/Skin) but the NPC must stop being bold, and "Mark as changed" can flag an NPC
    ''' with no overlay at all. Sidecar hydration (<see cref="HydrateAppliedPresetsFromSidecars"/>)
    ''' does NOT mark dirty — those BodyMorphs were already persisted in a prior Save.</summary>
    Private ReadOnly _dirtyNpcs As New HashSet(Of UInteger)

    ''' <summary>Bold font for dirty NPC nodes, lazily derived from the tree's font on first dirty
    ''' paint and reused (one allocation, not per-paint). Disposed in <see cref="MainForm_FormClosing"/>.</summary>
    Private _dirtyNodeFont As Font
    ''' <summary>Strikeout font for NPC nodes marked-to-delete (in <see cref="_recordsToRemove"/>), lazily
    ''' derived once from the tree's font. Disposed in <see cref="MainForm_FormClosing"/>.</summary>
    Private _deleteNodeFont As Font

    ''' <summary>FormID of the NPC node the tree context menu was opened on. Set in
    ''' <see cref="TreeViewNPCs_FilaClickeada"/>, consumed by the Mark/Reset menu handlers.</summary>
    Private _contextMenuNpcFormID As UInteger

    ''' <summary>Flag an NPC as having unsaved changes (bold in the tree) and anchor what <paramref name="host"/> (or the main view)
    ''' shows of it (<see cref="MarcarPendiente"/>). Idempotent. The tree is refreshed only when the NPC entered now, as always.</summary>
    Private Sub MarkNpcDirty(npcFormID As UInteger, host As NpcRenderHost)
        If MarcarPendiente(npcFormID, host) Then RefreshTreeAfterDirtyChange()
    End Sub

    ''' <summary>Clear an NPC's dirty flag (no longer bold) and its anchor (<see cref="QuitarMarcaDePendiente"/>). Idempotent.</summary>
    Private Sub ClearNpcDirty(npcFormID As UInteger)
        If QuitarMarcaDePendiente(npcFormID) Then RefreshTreeAfterDirtyChange()
    End Sub

    ''' <summary>«Hornear lo que se veia al editar» (RE-Tooling docs\pre_s7_s7\propuesta_edicion_variante.md 2.3, hl-06): THE ONE ENTRANCE
    ''' to the mark of a pending edit. Adds the NPC to <see cref="_dirtyNpcs"/> and, with a <paramref name="host"/>, anchors what that host
    ''' (or, as <see cref="HostQueMuestra"/> falls back, the main view) shows of it (<see cref="AnotarVista"/>); no host shows it = the
    ''' anchor it had stays (the last that was seen of it). True if the NPC entered now. It does NOT refresh the tree: each caller keeps
    ''' its refresh (one by one, once after a loop, or the Reset's repopulation).</summary>
    Private Function MarcarPendiente(npcFormID As UInteger, host As NpcRenderHost) As Boolean
        If npcFormID = 0UI Then Return False
        Dim nuevo = _dirtyNpcs.Add(npcFormID)
        If host IsNot Nothing Then
            Dim h = HostQueMuestra(npcFormID, host)
            If h IsNot Nothing Then AnotarVista(h.LastRenderedState, h)
        End If
        Return nuevo
    End Function

    ''' <summary>2.2: THE ONE EXIT of the mark - the mark and the anchor go together (the Save, the Reset of an NPC without a sidecar row,
    ''' a record dropped by the Save), so an anchor never lives without the mark. True if the NPC was marked.</summary>
    Private Function QuitarMarcaDePendiente(npcFormID As UInteger) As Boolean
        Dim estaba = _dirtyNpcs.Remove(npcFormID)
#If DEBUG Then
        ' mutant elecciones-no-se-descartan (EstadoAbGate --variant-guardar [descartes]): the anchor survives the exit of the mark
        If NpcGateMutant.Activo("elecciones-no-se-descartan") Then Return estaba
#End If
        SyncLock _vistasAlEditar
            _vistasAlEditar.Remove(npcFormID)
        End SyncLock
        Return estaba
    End Function

    ''' <summary>hl-07: the anchor only - the Reset of an NPC with a sidecar row keeps it pending (the next Save prunes the disk) but its
    ''' edit was reverted, so the view that was anchored is no longer its; the next anchor is the first publication of it after this.</summary>
    Private Sub QuitarAncla(npcFormID As UInteger)
#If DEBUG Then
        ' mutant reset-sidecar-conserva-ancla (EstadoAbGate --variant-guardar [reset-sidecar]): the Reset keeps the reverted anchor
        If NpcGateMutant.Activo("reset-sidecar-conserva-ancla") Then Return
#End If
        SyncLock _vistasAlEditar
            _vistasAlEditar.Remove(npcFormID)
        End SyncLock
    End Sub

    ''' <summary>«Hornear lo que se veia al editar» 2.2: the view last seen of each NPC with a pending edit (root -> <see cref="VistaDeRaiz"/>).
    ''' Written by <see cref="AnotarVista"/> (the publication of a state and the mark), removed with the mark (<see cref="QuitarMarcaDePendiente"/>)
    ''' or alone (<see cref="QuitarAncla"/>); read by <see cref="VistaPara"/>, <see cref="AnclaDeLaCarga"/> and copied by
    ''' <see cref="LecturaDeHorneado"/>. Every access under its lock: a reader may run off the UI thread (a walker of the leaf policy).</summary>
    Private ReadOnly _vistasAlEditar As New Dictionary(Of UInteger, VistaDeRaiz)

    ''' <summary>2.3: THE ONE WRITER of the anchor. <paramref name="estado"/> of an NPC with a pending edit becomes its anchor (decision R4 of the
    ''' user, 20-dic, «La ultima que vi»), with the outfit <paramref name="host"/> shows of it (<see cref="AtuendoMostrado"/>, hl-09).</summary>
    Private Sub AnotarVista(estado As NPCVisualState, host As NpcRenderHost)
        If estado Is Nothing OrElse Not _dirtyNpcs.Contains(estado.RootNpcFormID) Then Return
        Dim v = VistaDeRaiz.DelEstado(estado, RopaParaElAncla(estado.RootNpcFormID, host))
        SyncLock _vistasAlEditar
            _vistasAlEditar(estado.RootNpcFormID) = v
        End SyncLock
    End Sub

    ''' <summary>hli-02: the outfit the anchor keeps. The main view's is the one the user chose (its entries and the entry selected in the combo,
    ''' <see cref="AtuendoMostrado"/>); an editor's host (Edit Face, Edit Body, the outfit picker) holds its own entries, without the combo's entry and,
    ''' in the picker, the candidate outfit being previewed - so a publication of an editor keeps the outfit the anchor had, or the main view's when it
    ''' shows that NPC, and never puts the editor's (a Cancel leaves no repaint of the main view that would set it back).</summary>
    Private Function RopaParaElAncla(raiz As UInteger, host As NpcRenderHost) As AtuendoEnPantalla
        If host Is Nothing OrElse host Is _renderHost Then Return AtuendoMostrado(raiz, host)
#If DEBUG Then
        ' mutant editor-pone-su-ropa (EstadoAbGate --variant-guardar [editor-cancela]): the editor's entries go into the anchor (the defect of hli-02)
        If NpcGateMutant.Activo("editor-pone-su-ropa") Then Return AtuendoMostrado(raiz, host)
#End If
        Dim anterior = AnclaDe(raiz)
        If anterior IsNot Nothing Then Return anterior.Atuendo
        If _renderHost Is Nothing Then Return Nothing
        Return AtuendoMostrado(raiz, _renderHost)
    End Function

    ''' <summary>The anchor of <paramref name="raiz"/>, or Nothing.</summary>
    Private Function AnclaDe(raiz As UInteger) As VistaDeRaiz
        Dim v As VistaDeRaiz = Nothing
        SyncLock _vistasAlEditar
            _vistasAlEditar.TryGetValue(raiz, v)
        End SyncLock
        Return v
    End Function

    ''' <summary>Reflect a dirty-set change in the tree. When "Only changed" is active the dirty set
    ''' defines tree membership, so the tree is rebuilt; otherwise a cheap repaint updates the bold
    ''' styling without disturbing the node structure or selection.</summary>
    Private Sub RefreshTreeAfterDirtyChange()
        If CheckBoxOnlyChanged IsNot Nothing AndAlso CheckBoxOnlyChanged.Checked Then
            PopulateNPCTree(_pendingTreeFilter)
        Else
            TreeViewNPCs.Invalidate()
        End If
    End Sub

    ''' <summary>Open the LooksMenu preset picker for the currently selected NPC. On OK records
    ''' the preset as a per-NPC overlay and re-renders. The underlying NPC_Data records are NOT
    ''' mutated — see <see cref="_appliedPresets"/>.</summary>
    Private Async Sub ButtonLoadLooksmenu_Click(sender As Object, e As EventArgs) Handles ButtonLoadLooksmenu.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonLoadLooksmenu_Click")
        ' LooksMenu presets are the FO4 f4ee format (F4SE\Plugins\F4EE). SSE uses RaceMenu (.jslot): map the
        ' loaded .jslot onto a per-NPC overlay preset (RaceMenuPresetMapper.ApplyJslotToPreset) and re-render
        ' through the SAME overlay funnel the FO4 path uses (_appliedPresets + LoadNPCOnDemandAsyncFromExisting).
        If Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then
            Await LoadRaceMenuPresetForSseAsync()
            Return
        End If
        If _renderHost.CurrentBaseState Is Nothing Then Return

        Dim npcFormID = _renderHost.CurrentBaseState.RootNpcFormID
        Dim npc As NPC_Data = Nothing
        If Not _ctx.NpcCache.TryGetValue(npcFormID, npc) OrElse npc Is Nothing Then
            MessageBox.Show("Could not find NPC record in cache.", "Load LooksMenu",
                            MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return
        End If

        ' Resolve race for both the header label AND the optional race-compatibility filter.
        ' The filter checks each preset's HeadPartFormIDs against HDPT.RNAM/FLST + RACE defaults
        ' and each FaceTintLayer.Index against RACE.Male/FemaleTintTemplateGroups, hiding presets
        ' that would partially-apply to this NPC.
        Dim raceFormID As UInteger = _renderHost.CurrentBaseState.RaceFormID
        Dim raceDisplay As String = $"0x{raceFormID:X8}"
        Dim race As Canon.IRace = Nothing
        Dim raceRec = _pluginManager.GetRecord(raceFormID)
        If raceRec IsNot Nothing Then
            race = _ctx.ParseRaceCanonCached(raceRec)
            If race IsNot Nothing AndAlso Not String.IsNullOrEmpty(race.EditorID) Then
                raceDisplay = race.EditorID
            End If
        End If
        Dim gender As Byte = If(_renderHost.CurrentBaseState.IsFemale, CByte(1), CByte(0))
        Dim raceDefaultsForLm As IEnumerable(Of UInteger) =
            race.HeadPartsDe(_renderHost.CurrentBaseState.IsFemale)

        ' Snapshot the overlay state *before* the dialog opens so we can roll back on Cancel.
        ' The dialog drives a live preview via PreviewRequested on every selection change; if the
        ' user picks Cancel we must restore whatever was applied (or unapplied) prior to opening.
        Dim priorOverlay = NpcRecordOverlay.OverlayDeAutoria(npcFormID, _appliedPresets)
        Dim hadPriorOverlay As Boolean = priorOverlay IsNot Nothing

        ' Determine whether the NPC's body NIF has BODYTRI extra-data on its root, so the dialog
        ' can default the "Apply BodySlide sliders" checkbox sensibly. If no shape carries
        ' BODYTRI, the engine wouldn't apply BodyMorphs in-game either — so default unchecked.
        ' User can override.
        Dim npcHasBodyTri = NpcHasAnyBodyTri()

        Dim selected As LooksmenuLoader.LooksmenuPreset = Nothing
        Dim dialogResult As DialogResult
        ' The two F4SE catalogs feed the dialog's "Show incompatible" audit: an overlay/skin-template id the
        ' preset names but no installed mod registers applies NOTHING in-game (engine parity: GetTemplateByName
        ' → null → skipped). Passing the ids lets the report say "not installed" instead of "not checked".
        Using dlg As New LooksmenuLoad_Form(_pluginManager, _resHeadParts, _dataPath, gender, raceDisplay, npcHasBodyTri,
                                            raceFormID, race, raceDefaultsForLm,
                                            knownOverlayTemplateIds:=GetOverlayTemplateIds(gender = 1),
                                            knownLmSkinTemplateIds:=GetLmSkinTemplateCandidates(gender = 1).Select(Function(t) t.Id))
            ' priorOverlay is the preserve BASELINE for the unticked categories: the live preview keeps
            ' rewriting _appliedPresets as the user clicks around, so reading the current overlay would
            ' preserve the previously PREVIEWED preset instead of the NPC's own look.
            AddHandler dlg.PreviewRequested, Sub(s, args) PreviewLooksmenuOverlay(npcFormID, npc, args.Preset, args.Options, priorOverlay)
            dialogResult = dlg.ShowDialog(Me)
            selected = dlg.SelectedPreset
        End Using

        If dialogResult <> DialogResult.OK Then
            ' Cancel / [X] / Esc → restore pre-dialog overlay state and re-render.
            If hadPriorOverlay Then
                _appliedPresets(npcFormID) = priorOverlay
            Else
                _appliedPresets.Remove(npcFormID)
            End If
            Try
                Dim restoreVersion = Interlocked.Increment(_previewRequestVersion)
                Await LoadNPCOnDemandAsyncFromExisting(npc, restoreVersion)
            Catch ex As Exception
                MessageBox.Show($"Failed to restore preview after cancel: {ex.Message}",
                                "Load LooksMenu", MessageBoxButtons.OK, MessageBoxIcon.Error)
            End Try
            Return
        End If

        If selected Is Nothing Then Return

        ' OK path: the live preview already left `selected` applied in _appliedPresets and rendered.
        ' ⛔ LA PUERTA: si lo que quedo aplicado cambia una categoria que este NPC HEREDA, se lo desprende
        ' -- materializar el bucket Traits, bajar el bit y congelar la cadena. Sin esto el preset recien
        ' cargado seria INVISIBLE en las categorias heredables (se dibujarian desde la plantilla) y el motor
        ' se lo pisaria al cargar el ESP.
        ' ⛔ Se compara contra el overlay PRE-DIALOGO: contra el que el preview vino reescribiendo, la
        ' comparacion seria del preset contra si mismo y no cambiaria nunca.
        Dim desprendioFO4 As Boolean = False
        Dim falloDesprenderFo4 = AutorearOverlay(npcFormID, NpcRecordOverlay.OverlayDeAutoria(npcFormID, _appliedPresets), priorOverlay, desprendioFO4)
        If falloDesprenderFo4 IsNot Nothing Then
            MessageBox.Show(Me, falloDesprenderFo4, "Preset not applied", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Try
                Dim restoreVersion = Interlocked.Increment(_previewRequestVersion)
                Await LoadNPCOnDemandAsyncFromExisting(npc, restoreVersion)
            Catch ex As Exception
            End Try
            Return
        End If
        ' ⛔ Si la puerta DESPRENDIO, el cuadro que quedo en pantalla es el de ANTES: el record cacheado
        ' cambio (bit abajo + bucket del terminal copiado) y el NPC pasa a dibujarse con SU preset en vez de
        ' con lo heredado. El "nothing to re-render" de antes valia mientras la puerta no existia.
        If desprendioFO4 Then
            Try
                Dim reVersion = Interlocked.Increment(_previewRequestVersion)
                Await LoadNPCOnDemandAsyncFromExisting(npc, reVersion)
            Catch ex As Exception
                Logger.LogLazy(Function() $"[DESPRENDER] re-render tras desprender fallo: {ex.GetType().Name}: {ex.Message}")
            End Try
        End If
        MarkNpcDirty(npcFormID, _renderHost)

        ' ⛔ ACÁ VIVÍAN DOS BUCLES CON EL CUERPO VACÍO: uno recorría HeadPartFormIDs resolviendo el HDPT y
        ' calculando un `typeLabel` que no usaba, y el otro recorría UnresolvedHeadParts sin hacer nada.
        ' Eran un log al que alguien le sacó el contenido y le dejó el esqueleto. Además de costar un
        ' GetRecord + ParseHdptCached por parte en cada carga de preset, hacían PARECER que existía un
        ' camino que trataba lo no resuelto — me mandó a buscarlo a mí. Lo que un lector necesita saber
        ' está en la ListView del editor (ver EditFace_Form.BuildUnresolvedHeadPartRow) y en el auditor
        ' de compatibilidad (PresetCompatibilityReport.AuditMissingMasters), que sí lo muestran.
    End Sub

    ''' <summary>SSE counterpart of <see cref="ButtonLoadLooksmenu_Click"/>: pick a RaceMenu <c>.jslot</c>,
    ''' map it onto the current NPC's overlay preset via <see cref="RaceMenuPresetMapper.ApplyJslotToPreset"/>,
    ''' and re-render through the same overlay funnel the FO4 path uses (_appliedPresets +
    ''' LoadNPCOnDemandAsyncFromExisting). The applied .jslot is mapped onto a CLONE of any pre-existing
    ''' overlay so we can restore the prior state on failure.</summary>
    Private Async Function LoadRaceMenuPresetForSseAsync() As Task
        If _renderHost.CurrentBaseState Is Nothing Then Return

        Dim npcFormID = _renderHost.CurrentBaseState.RootNpcFormID
        Dim npc As NPC_Data = Nothing
        If Not _ctx.NpcCache.TryGetValue(npcFormID, npc) OrElse npc Is Nothing Then
            MessageBox.Show("Could not find NPC record in cache.", "Load RaceMenu",
                            MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return
        End If

        ' Resolve race for the header AND the race-compatibility filter (same as the FO4 Load path). RaceMenu is
        ' race-aware too: HeadPartResolver.IsPresetCompatibleWithRace validates the preset's headParts against the
        ' NPC's RACE the same way. (SSE armor uses a flat per-race ARMA list; that governs skin/armor RESOLUTION,
        ' not preset compatibility — the headPart/RACE check here is the right race gate for the preset browser.)
        Dim raceFormID As UInteger = _renderHost.CurrentBaseState.RaceFormID
        Dim raceDisplay As String = $"0x{raceFormID:X8}"
        Dim race As Canon.IRace = Nothing
        Dim raceRec = _pluginManager.GetRecord(raceFormID)
        If raceRec IsNot Nothing Then
            race = _ctx.ParseRaceCanonCached(raceRec)
            If race IsNot Nothing AndAlso Not String.IsNullOrEmpty(race.EditorID) Then raceDisplay = race.EditorID
        End If
        Dim gender As Byte = If(_renderHost.CurrentBaseState.IsFemale, CByte(1), CByte(0))
        Dim raceDefaultsForLm As IEnumerable(Of UInteger) =
            race.HeadPartsDe(_renderHost.CurrentBaseState.IsFemale)

        ' RaceMenu preset directory (skee64 PapyrusCharGen.cpp): Data\SKSE\Plugins\CharGen\Presets. Same
        ' _dataPath Data-root the FO4 Save path composes its F4SE\Plugins\F4EE\Presets path from.
        Dim presetsDir = IO.Path.Combine(_dataPath, "SKSE", "Plugins", "CharGen", "Presets")

        ' Snapshot the overlay state *before* the dialog opens so we can roll back on Cancel. The browser drives a
        ' live preview via PreviewRequested on every selection change (same funnel as FO4); Cancel restores this.
        Dim priorOverlay = NpcRecordOverlay.OverlayDeAutoria(npcFormID, _appliedPresets)
        Dim hadPriorOverlay As Boolean = priorOverlay IsNot Nothing

        ' UN read + UN parse del .jslot, DOS mapeos (el formato de RaceMenu no responde ambas con un objeto):
        '   • APPLY, sobre un CLONE del overlay previo -> con qué queda el NPC. El clone es el ESTADO ACTUAL del
        '     actor, que skee64 ApplyPresetData (PresetInterface.cpp:125-292) sobreescribe IN PLACE: casi todo lo
        '     REEMPLAZA sin condición (head parts :131-175, weight :177, sculpt :221, custom :228, transforms :270,
        '     bodyMorphs :286) y el mapper lo pisa igual; lo único que HEREDA del estado previo es lo que el motor
        '     escribe posicional o condicionado — NAM9/NAMA índice a índice (:182-192, sólo los que el archivo
        '     trae), headTexture sólo `if (presetData->headTexture)` (:147) y las tints cuando el archivo no trae
        '     ninguna (:194-218 itera las del archivo; con 0 entradas no escribe nada). Alimenta el preview y OK.
        '   • DISPLAY, sobre un preset VACÍO -> qué trae el ARCHIVO. Alimenta conteos por categoría, filtro de
        '     compatibilidad de raza y el reporte, para no atribuirle al preset contenido propio del NPC.
        ' Nothing si el archivo no se puede leer (el browser lo saltea). SourcePath/Gender se estampan para el label.
        Dim mapper As Func(Of String, LooksmenuLoad_Form.SsePresetMapping) =
            Function(fp As String) As LooksmenuLoad_Form.SsePresetMapping
                Try
                    Dim j = RaceMenuJslot.Load(IO.File.ReadAllBytes(fp))
                    If j Is Nothing Then
                        ' Nothing = el MOTOR lo rechaza entero (skee64 PresetInterface.cpp:898-954: firma/versión/mods, o
                        ' una conversión de jsoncpp que lanza fuera de todo try/catch). No es un defecto de la app: el
                        ' juego tampoco lo carga. Se anota para que "no aparece en la lista" tenga explicación.
                        Logger.LogLazy(Function() $"[RM-PRESET] '{fp}': RaceMenu lo rechaza (PresetInterface.cpp:898-954: firma, versión, mods o una conversión de jsoncpp que lanza); no se lista.")
                        Return Nothing
                    End If
                    ' raceFormID + gender → translate the .jslot POSITIONAL tint index to the record TINI value
                    ' (RaceMenuPresetMapper.JslotIndexToTini). Without it the skin tone / per-layer texture bind to the
                    ' wrong RACE layer on races whose TINI != position (incl. the body-QNAM skin tone at position 0).
                    Dim applied = If(priorOverlay IsNot Nothing, LooksmenuLoader.ClonePreset(priorOverlay),
                                                                New LooksmenuLoader.LooksmenuPreset() With {.Gender = gender})
                    ' capasBase = lo que el NPC YA TENÍA. El motor escribe la máscara de tinte EN EL LUGAR y por
                    ' posición (PresetInterface.cpp:197): lo que el archivo no cubre queda como estaba. Se lo pasamos
                    ' SOLO a este mapeo — el de abajo responde "qué trae el ARCHIVO" y fusionar ahí le atribuiría al
                    ' archivo tintes del NPC. Si `applied` ya trae tintes autorados, el mapper usa esos y no esto.
                    RaceMenuPresetMapper.ApplyJslotToPreset(j, applied, _pluginManager, raceFormID, gender = CByte(1),
                                                           capasBase:=LooksmenuLoader.CapasDeTinteSseDelRecord(npc.Record))
                    applied.SourcePath = fp
                    applied.Gender = gender

                    Dim fileOnly As New LooksmenuLoader.LooksmenuPreset() With {.Gender = gender}
                    RaceMenuPresetMapper.ApplyJslotToPreset(j, fileOnly, _pluginManager, raceFormID, gender = CByte(1))
                    fileOnly.SourcePath = fp

                    Return New LooksmenuLoad_Form.SsePresetMapping(applied, fileOnly)
                Catch
                    Return Nothing
                End Try
            End Function

        Dim npcHasBodyTri = NpcHasAnyBodyTri()
        Dim selected As LooksmenuLoader.LooksmenuPreset = Nothing
        Dim dialogResult As DialogResult
        Using dlg As New LooksmenuLoad_Form(_pluginManager, _resHeadParts, _dataPath, gender, raceDisplay, npcHasBodyTri,
                                            raceFormID, race, raceDefaultsForLm,
                                            isSse:=True, ssePresetsDir:=presetsDir, sseMapper:=mapper)
            ' Same baseline rule as the FO4 path: preserve from the PRE-DIALOG overlay, not from the one
            ' the live preview is currently rewriting.
            AddHandler dlg.PreviewRequested, Sub(s, args) PreviewLooksmenuOverlay(npcFormID, npc, args.Preset, args.Options, priorOverlay)
            dialogResult = dlg.ShowDialog(Me)
            selected = dlg.SelectedPreset
        End Using

        If dialogResult <> DialogResult.OK Then
            ' Cancel / [X] / Esc → restore pre-dialog overlay state and re-render.
            If hadPriorOverlay Then _appliedPresets(npcFormID) = priorOverlay Else _appliedPresets.Remove(npcFormID)
            Try
                Dim restoreVersion = Interlocked.Increment(_previewRequestVersion)
                Await LoadNPCOnDemandAsyncFromExisting(npc, restoreVersion)
            Catch ex As Exception
                MessageBox.Show($"Failed to restore preview after cancel: {ex.Message}",
                                "Load RaceMenu", MessageBoxButtons.OK, MessageBoxIcon.Error)
            End Try
            Return
        End If

        If selected Is Nothing Then Return
        ' OK: the live preview already left `selected` applied in _appliedPresets and rendered.
        ' ⛔ LA PUERTA: si lo que quedo aplicado cambia una categoria que este NPC HEREDA, se lo desprende
        ' -- materializar el bucket Traits, bajar el bit y congelar la cadena. Sin esto el preset recien
        ' cargado seria INVISIBLE en las categorias heredables (se dibujarian desde la plantilla) y el motor
        ' se lo pisaria al cargar el ESP.
        ' ⛔ Se compara contra el overlay PRE-DIALOGO: contra el que el preview vino reescribiendo, la
        ' comparacion seria del preset contra si mismo y no cambiaria nunca.
        Dim desprendioSSE As Boolean = False
        Dim falloDesprender = AutorearOverlay(npcFormID, NpcRecordOverlay.OverlayDeAutoria(npcFormID, _appliedPresets), priorOverlay, desprendioSSE)
        If falloDesprender IsNot Nothing Then
            MessageBox.Show(Me, falloDesprender, "Preset not applied", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Try
                Dim restoreVersion = Interlocked.Increment(_previewRequestVersion)
                Await LoadNPCOnDemandAsyncFromExisting(npc, restoreVersion)
            Catch ex As Exception
            End Try
            Return
        End If
        If desprendioSSE Then
            Try
                Dim reVersion = Interlocked.Increment(_previewRequestVersion)
                Await LoadNPCOnDemandAsyncFromExisting(npc, reVersion)
            Catch ex As Exception
                Logger.LogLazy(Function() $"[DESPRENDER] re-render tras desprender fallo: {ex.GetType().Name}: {ex.Message}")
            End Try
        End If
        MarkNpcDirty(npcFormID, _renderHost)
    End Function

    ''' <summary>Live-preview handler invoked by <see cref="LooksmenuLoad_Form.PreviewRequested"/>
    ''' on every selection change AND on every category toggle. Applies (or removes) the overlay and
    ''' triggers a non-blocking re-render. Concurrency-safe via _previewRequestVersion: rapid clicks
    ''' supersede each other, only the latest survives.
    ''' <para><paramref name="baseline"/> is the PRE-DIALOG overlay: the value the unticked categories
    ''' preserve. It must NOT be read from _appliedPresets here — this very method keeps overwriting that
    ''' entry, so the previously previewed preset would become the "NPC's own look".</para></summary>
    Private Sub PreviewLooksmenuOverlay(npcFormID As UInteger, npc As NPC_Data,
                                        preset As LooksmenuLoader.LooksmenuPreset,
                                        options As PresetCategories.PresetCategoryOptions,
                                        baseline As LooksmenuLoader.LooksmenuPreset)
        If preset Is Nothing Then
            _appliedPresets.Remove(npcFormID)
        Else
            ' Same per-category merge Paste Look uses: ticked categories come from the preset, unticked
            ' ones from the baseline overlay (else the raw record). BuildFiltered clones, so the dialog's
            ' parsed object stays intact when the user toggles categories without re-selecting.
            Dim isSseGame = (Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim)
            ' ⛔ El `targetRaw` es el record EFECTIVO, no el propio: para un heredero, las categorias que
            ' el usuario NO tildo tienen que revertir a lo que se esta VIENDO (lo del terminal), no a los
            ' campos vacios de X. Con el record propio, un Load de solo "BodySlide sliders" sobre un
            ' heredero armaba un preset que declaraba tintes y morfos VACIOS, y eso lo desprendia y le
            ' borraba la cara. Ver `RecordEfectivoParaAutoria`.
            Dim toApply = PresetCategoryFilter.BuildFiltered(preset, RecordEfectivoParaAutoria(npcFormID, npc),
                                                            baseline, options, isSseGame,
                                                            ResolveHdptForOrphanCascade(), AddressOf ResolveLmSkinTemplate)
            ' ⛔⛔ PUNTO 15 (D7): EL SEXO EFECTIVO, no el bit crudo de `npc`. El bundle de la plantilla de piel
            ' elige cara/cabeza por sexo (SkinInterface.cpp:292-320) y la validacion de tintes elige la plantilla
            ' de tintes de la raza por sexo (CharGenInterface.cpp:512-527), y los dos preguntan por el sexo del
            ' ACTOR -- el de la base viva, que para un heredero trae el 0x1 FUSIONADO de la plantilla (SSE
            ' 0x1403C20E3, FO4 0x1406582C5).
            ' ⛔ RONDA 11 (aud-07): UNA sede del sexo efectivo para el Load y el guardado (`SexoEfectivoDeLaSesion` =
            ' `NpcOverrideSaver.SexoEfectivoParaGuardado` con el contexto de guardado de la app). Antes el Load lo leia
            ' de `RecordEfectivoParaAutoria(...).Record` y el guardado de `NpcTemplateMaterializer.SexoEfectivo`: dos
            ' caminos que podian contestar distinto para el mismo NPC.
            ' ⛔ RONDA 14 (rev-35, DECISIONES 15b): el bundle y la validacion viven en `AjustarPresetAlSexoDelDestino`,
            ' la MISMA sede que usa Paste Look (`ArmarPresetDePegado`).
            ' ⛔ RONDA 15 (DECISIONES 15b refinado, 15-sep): el Load SIGUE validando las capas de tinte -- es el
            ' LoadPreset del motor (f4ee CharGenInterface.cpp:512-527). El que dejo de validar es el PASTE.
            ' ⛔⛔ RONDA 19 (rev-55, rev-61): UN SOLO contexto por Load, armado aca, para el sexo Y para la raza efectiva
            ' con la que se validan los tintes. Dos contextos serian dos lecturas de la sesion para la misma pregunta.
            Dim ctxDeCarga = NuevoContextoDeGuardado()
            AjustarPresetAlSexoDelDestino(npcFormID, npc, preset, toApply, options, isSseGame,
                                          SexoEfectivoDeLaSesion(npc, ctxDeCarga), ctxDeCarga, retirarInyeccionDeOtroSexo:=False,
                                          validarTintes:=True)

            ' Record which raw Misc (hairlines) this preset orphans by REPLACING a main-type parent
            ' (e.g. a hair swap): compute it HERE, at the apply point, so Save drops them the same way
            ' Edit Face does — the decision lives where the swap happens, not lazily at bake. No-op
            ' (empty set) when no parent was replaced, so lashes/AO/wet on untouched parents are safe.
            ' Recomputed AFTER MaterializeLmTemplateBundleToPreset (which can inject head/headRear HDPTs),
            ' so this supersedes the set BuildFiltered computed on the pre-materialize list.
            toApply.SuppressedRawHeadPartFormIDs = HeadPartResolver.ComputeReplacedParentOrphanMisc(
                npc.Record.PartesDeCabeza(), toApply.HeadPartFormIDs, ResolveHdptForOrphanCascade())

            ' ⚠ Esto es el BEGIN de la transaccion, no su escritura: corre en CADA cambio de seleccion y en
            ' CADA tilde de categoria. La puerta del desprendimiento va en el COMMIT -- donde el dialogo sale
            ' con OK -- o el aviso saltaria por cada click y el usuario aprenderia a apagarlo.
            _appliedPresets(npcFormID) = toApply
        End If
        Dim previewVersion = Interlocked.Increment(_previewRequestVersion)
        ' Fire-and-forget: the Async lambda runs on the UI sync context (LoadNPCOnDemandAsyncFromExisting
        ' already marshals back to the UI thread for the render). Errors are swallowed silently here —
        ' the user is mid-selection and a popup would be more disruptive than a stale preview.
        Dim _unused = PreviewLooksmenuOverlayAsync(npc, previewVersion)
    End Sub

    ''' <summary>FormID → parsed HDPT resolver (cached via <c>_ctx.ParseHdptCached</c>) for the
    ''' head-part orphan-cascade helpers in <see cref="HeadPartResolver"/>. Returns Nothing for
    ''' non-HDPT or unresolved FormIDs.</summary>
    Private Function ResolveHdptForOrphanCascade() As Func(Of UInteger, Canon.IHdpt)
        Return Function(fid As UInteger) As Canon.IHdpt
                   If fid = 0UI Then Return Nothing
                   ' ⛔ Por la SEDE: con el `GetRecord` que había acá, un head part BORRADOR daba Nothing y
                   ' la cascada de huérfanos no lo veía. Ver el ⛔ de `NpcMeshCollector`.
                   Return _ctx.GetParsedHdpt(fid)
               End Function
    End Function

    ''' <summary>True if any shape of the currently rendered NPC carries BODYTRI extra-data on
    ''' its NIF root. Used to default the "Apply BodySlide sliders" checkbox in the Load
    ''' LooksMenu dialog.</summary>
    Private Function NpcHasAnyBodyTri() As Boolean
        If _renderHost.LastRenderData Is Nothing OrElse _renderHost.LastRenderData.Shapes Is Nothing Then Return False
        For Each shape In _renderHost.LastRenderData.Shapes
            Dim meshKey As String = Nothing
            If _renderHost.LastRenderData.MeshDictKeys IsNot Nothing Then _renderHost.LastRenderData.MeshDictKeys.TryGetValue(shape, meshKey)
            If BodySlideTriResolver.ResolveAndLoad(shape, meshKey) IsNot Nothing Then Return True
        Next
        Return False
    End Function

    Private Async Function PreviewLooksmenuOverlayAsync(npc As NPC_Data, requestVersion As Integer) As Task
        Try
            Await LoadNPCOnDemandAsyncFromExisting(npc, requestVersion)
        Catch ex As Exception
            Logger.LogLazy(Function() $"[OVERLAY-PREVIEW] fire-and-forget overlay preview failed: {ex.GetType().Name}: {ex.Message}")
        End Try
    End Function

    ''' <summary>Same flow as <see cref="LoadNPCOnDemandAsync"/> but skipping EnsureAssetDictionary
    ''' (already mounted) — used after applying / removing an overlay to re-resolve from scratch
    ''' so the resolver picks up the updated overlay state.
    ''' <para>Optional <paramref name="host"/> overrides the default <c>_renderHost</c> so an
    ''' editor form can drive its own embedded preview via <see cref="RenderInHostAsync"/>. When
    ''' <c>Nothing</c> the MainForm's host is used, which is the legacy behaviour.</para></summary>
    ''' <param name="pinElegido">pre-S7 paso 6e: the anchor of a choice in «Variant» / «Outfit variant»
    ''' (NpcStateResolver.PinDeLaEleccion); Nothing = the anchor of the state on screen.</param>
    Private Async Function LoadNPCOnDemandAsyncFromExisting(npc As NPC_Data, requestVersion As Integer, Optional host As NpcRenderHost = Nothing,
                                                            Optional pinElegido As NpcStateResolver.LeveledLeafPin = Nothing) As Task
        If host Is Nothing Then host = _renderHost
        Dim baseState As NPCVisualState = Nothing
        ' NINGUNO de los llamadores de este camino es un gesto de azar (Reset NPC, RenderInHostAsync de
        ' los dos editores y del picker de outfit, cancel de Load LooksMenu/RaceMenu, preview de overlay,
        ' NPC Editor OK, Edit Outfit, ReloadCurrentNpcFull, Paste Look, readback del Save): todos ANCLAN.
        ' El ancla se calcula ACA y no dentro del resolver porque un host de EDITOR nace con
        ' LastRenderedState = Nothing y hay que caer al del MainForm — que es lo que el usuario tenia en
        ' pantalla al apretar Edit.
        ' pre-S7 paso 6 (rv-84, 6.0.2 (a)): the anchor carries the published elections too - the combination, the worn ARMO's and the leaf of
        ' each slot (HojasPorRanura) - so a gesture that is not a draw keeps what is on screen (plan «6a»: «los gestos que no son de azar
        ' arman el ancla desde el estado publicado»)
        ' (§3l: and the combination's context and the legendary, by the one function that builds an anchor from a state)
        ' §3t (user decision of 10-dic, pre_s7\decisiones_usuario.md:148, «Conservar el atuendo»): and the outfit on screen, kept while the
        ' NPC's outfit is the same (AtuendoDelGesto); before it this path drew the outfit again (BuildOutfitComboEntries), in S6 too.
        ' «Hornear lo que se veia al editar» 2.6.1: the choice in the bar, else the state on screen, else the anchor of a pending NPC (R5),
        ' decided by the one function of the three loads (AnclaDeLaCarga)
        Dim carga = AnclaDeLaCarga(npc.FormID, host, TipoDeCarga.DesdeExistente, pinElegido)
        Dim atuendo As (Entradas As List(Of OutfitComboEntry), Reconstruidas As Boolean, Indice As Integer) = Nothing
        Await Task.Run(Sub()
                           Dim r = ResolverLaCarga(npc, host, carga, Nothing)
                           baseState = r.Estado
                           atuendo = r.Atuendo
                       End Sub)
        If requestVersion <> _previewRequestVersion Then Return

        ' Tint caches are per-NPC: paths/keys tied to one actor's race/skin TXST are not
        ' valid for another, and a poisoned entry (negative cache, GL upload that came back
        ' silently corrupt) would otherwise leak into every subsequent NPC. ClearFaceTintCaches
        ' drops _tintBytesCache + TintGpuCache + PristineDiffusePixels in one shot — the three
        ' caches share the same per-NPC invariant. Keep them across same-NPC reloads
        ' (overlay edits, paste look) so live tint refreshes stay fast on the second click.
        If host.CurrentBaseState IsNot Nothing AndAlso baseState IsNot Nothing _
           AndAlso host.CurrentBaseState.RootNpcFormID <> baseState.RootNpcFormID Then
            ' EL HOST VA EXPLÍCITO — el mismo con el que se decidió dos líneas arriba. Sin pasarlo,
            ' ClearFaceTintCaches caía al `_hostProvider()` (siempre el del MainForm) y limpiaba el host
            ' equivocado cuando esto se llama desde un formulario editor.
            _faceTintResolver.ClearFaceTintCaches(host)
        ElseIf host.CurrentBaseState Is Nothing Then
            ' Defensive: very first load of any NPC after process start — nothing to clear.
        End If

        host.CurrentBaseState = baseState

        ' Main-form UI is updated ONLY when rendering into the main host. Editor / outfit-picker hosts
        ' keep their sampled outfit on the host (host.OutfitEntries) and DON'T touch the MainForm-global
        ' outfit combo / record details / paste-enable — so an editor or picker render is fully isolated
        ' from the main viewer's state (the user's "no live preview en el render principal" rule).
        If host Is _renderHost Then
            _currentOutfitEntries = atuendo.Entradas
            ' §3t: the backup realization dies only with a new set of entries (a kept outfit keeps it)
            If atuendo.Reconstruidas Then OlvidarRespaldoDeRealizacion()

            ' Recompute Paste enable now that the target NPC may have changed race/gender.
            UpdatePasteLookEnabled()

            ' Refresh the right-side record details panel so weights / morphs / tints reflect the
            ' overlay-applied state instead of the raw record. ApplyPresetOverlayToNpcData returns
            ' the raw NPC_Data when there's no overlay registered, so this is also a no-op for the
            ' non-overlay path. Header fields (FormID/EditorID/Plugin) are preserved by the shallow
            ' copy so the panel still identifies the record correctly.
            Dim modelFormID = NpcStateFactory.FaceAppearanceSourceFormID(baseState)
            ' ⛔ El panel muestra LO QUE SE VE, asi que compone con el overlay de DIBUJO. Con la autoria
            ' pelada, en el transitorio (editor abierto, preview de un Load) el panel decia una cosa y el
            ' render mostraba otra.
            Dim effective = AplicarOverlayDeDibujo(baseState)
            PopulateRecordDetails(If(effective, npc), traitsYaResuelto:=effective IsNot Nothing)

            ' §3t: the entry selected on screen stays selected when its slot was kept
            PopulateOutfitCombo(atuendo.Indice)
        Else
            host.OutfitEntries = atuendo.Entradas
            If atuendo.Reconstruidas Then OlvidarRespaldoDeRealizacion()
        End If

        Await RenderCurrentStateAsync(requestVersion, host)
    End Function

#If DEBUG Then
    ''' <summary>El MISMO overlay, pero para GUARDAR: en modo estricto.
    ''' <para>⛔ La diferencia no es cosmética. Si el preset dice «usá la piel de la raza» y la raza no
    ''' resuelve —falta su plugin—, el guardado RECHAZA en vez de elegir por el usuario cuál de las dos
    ''' representaciones posibles queda en el archivo. El RENDER no puede rechazar: esta función la
    ''' comparten seis llamadores y uno de ellos corre en el hilo de UI al seleccionar un NPC, sin Try,
    ''' con UnhandledExceptionMode.ThrowException — tirar ahí cierra la aplicación. En render el WNAM
    ''' queda como está y el resolvedor cae al fallback de siempre.</para></summary>
    ''' <summary>⛔ Seam de arnes: llama a LA MISMA funcion del guardado, no a una copia. Un gate que
    ''' reimplementa la ley se mide a si mismo.
    ''' <para>⛔ RONDA 16 (DECISIONES 21): <paramref name="ctx"/> es el contexto del guardado en curso, como en
    ''' produccion. Nothing = el arnes no tiene uno a mano y se arma el de la sesion — eso es lo que hacia
    ''' produccion POR NPC hasta la ronda 15, y sigue disponible porque tambien es el camino del Load/Paste.</para>
    ''' <para>⛔⛔⛔ RONDA 18 (DECISIONES 22, rev-49): EL `If(ctx, ...)` VIVE ACA, EN EL SEAM, y en ningun otro lado. Desde
    ''' que `NpcRecordOverlay.SombraDeGuardado` resuelve el sexo ADENTRO con el `SaveContext` que recibe, el contexto
    ''' dejo de ser opcional aguas abajo: el delegado del guardado (<see cref="ApplyPresetOverlayParaGuardado"/>) lo
    ''' exige y la sede no tiene fallback. El unico que puede llegar sin contexto es un llamador que NO esta dentro de
    ''' un guardado, y ese es justamente este seam — asi que el de la sesion se arma una sola vez, aca.</para></summary>
    Friend Function SombraDeGuardadoParaArnes(raw As NPC_Data, fid As UInteger,
                                              Optional ctx As NpcOverrideSaver.SaveContext = Nothing) As NPC_Data
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.SombraDeGuardadoParaArnes")
        Return ApplyPresetOverlayParaGuardado(raw, fid, If(ctx, NuevoContextoDeGuardado()))
    End Function
#End If

    Private Function ApplyPresetOverlayParaGuardado(raw As NPC_Data, selectedNpcFormID As UInteger,
                                                    ctx As NpcOverrideSaver.SaveContext) As NPC_Data
        ' ⛔ La ley de "no se escribe lo que todavia hereda" vive en la SEDE, no aca: los gates de
        ' guardado no tienen MainForm y con la ley en este metodo no la podian ejercitar.
        ' ⛔⛔ RONDA 15: el SEXO con el que el overlay elige el bundle de la plantilla de piel LM (face TXST y
        ' head/headRear HDPT) es el EFECTIVO, por LA MISMA sede que el Load, el apply-script y la fila de BodyGen
        ' (`NpcOverrideSaver.SexoEfectivoParaGuardado`). Aca `raw` es el record CRUDO del heredero
        ' --`ComposeSaveShadow` parte de el y `MaterializarCategorias` es no-op sin edicion del editor-- asi que su bit
        ' propio NO es el efectivo y el guardado emitia PNAM/FTST del sexo equivocado, distinto de lo que el render
        ' mostraba (el render compone sobre `BaseDeDibujo`, que ya trae el 0x1 FUSIONADO).
        ' ⛔⛔ RONDA 16 (DECISIONES 21, rev-42): EL CONTEXTO SE REUSA, NO SE ARMA ACA. Este metodo es el delegado
        ' `SaveContext.ApplyPresetOverlayToNpcData` y el orquestador lo llama UNA VEZ POR NPC GUARDADO; armar un
        ' `SaveContext` adentro copiaba las SEIS listas de borradores por cada NPC, y encima leyendolas desde el hilo
        ' del guardado. Ahora llega el contexto del guardado EN CURSO.
        ' ⛔⛔⛔ RONDA 18 (DECISIONES 22, rev-49): Y ESTE DELEGADO YA NO DECIDE EL SEXO. Le pasa el contexto a
        ' `SombraDeGuardado`, que es la SEDE UNICA donde se llama a `SexoEfectivoParaGuardado` — antes esa llamada
        ' estaba escrita nueve veces (aca y en ocho arneses) y cada copia era un lugar donde podia aparecer otra
        ' politica de hoja. `ctx` es OBLIGATORIO: el `If(ctx, NuevoContextoDeGuardado())` esta en el seam de arnes
        ' (`SombraDeGuardadoParaArnes`), que es el unico llamador que puede no estar dentro de un guardado.
        Return NpcRecordOverlay.SombraDeGuardado(raw, selectedNpcFormID, _appliedPresets,
                                                 ctx:=ctx,
                                                 lmSkinTemplateResolver:=AddressOf ResolveLmSkinTemplate,
                                                 parseRace:=AddressOf _ctx.ParseRaceCanonCached)
    End Function

    ''' <summary>El overlay de AUTORIA del NPC dado, estampado sobre `raw`. El nombre dice la
    ''' pregunta: `appliedPresets(fid)` sin herencia.</summary>
    ''' <summary>⛔⛔ Compone sobre <paramref name="raw"/> el overlay DE DIBUJO del estado -- el que ya
    ''' trae resuelta la herencia. Es lo que tienen que usar los caminos de RENDER.
    ''' <para>Para un NO heredero devuelve exactamente lo mismo que `OverlayDeAutoria` estampado sobre el record:
    ''' `OverlayDeDibujo` cae a la bolsa VIVA de overlays. La diferencia es el heredero, y es la que hacia
    ''' que el tono de piel del cuerpo saliera de los tintes del terminal y la cara compuesta de los del
    ''' root.</para></summary>
    Friend Function AplicarOverlayDeDibujo(state As NPCVisualState) As NPC_Data
        ' ⛔⛔ RECIBE SOLO EL ESTADO, y eso es la mitad del arreglo. Mientras aceptaba un record por
        ' parametro, cada consumidor podia pasarle el equivocado -- y once le pasaban
        ' `GetParsedNpc(FaceAppearanceSourceFormID(state))`, o sea el record de la PLANTILLA. Con un solo
        ' argumento no hay forma de equivocarse: la base es la del estado y no hay otra.
        ' ⛔ `FaceAppearanceSourceFormID` sigue vivo, pero para la OTRA pregunta: que archivos de FaceGen
        ' carga el juego. Esa sigue siendo la plantilla mientras el NPC hereda.
        If state Is Nothing OrElse state.RecordBase Is Nothing Then Return Nothing
        ' ⛔⛔ DELEGA EN LA SEDE. Esto y `ComponerAutoriaSobre` componian EXACTAMENTE lo mismo
        ' --base + autoria del root, porque `OverlayDeDibujo` devuelve `OverlayDeAutoria(RootNpcFormID)`--
        ' y aun asi diferian: uno estampaba la raza efectiva sin preset y el otro no. Yo mismo defendi
        ' que eran distintos ("uno compone el overlay del TERMINAL") y era FALSO: repeti un modelo viejo
        ' en vez de leer la funcion.
        ' ⛔ Y LA SEDE, por lo mismo que en `TryApplyFaceTints`: el resolvedor de la plantilla de
        ' piel y la sede de head parts sirven a la misma rama. Este era el TERCERO que la omitía.
        Return NpcRecordOverlay.ComponerAutoriaSobre(state.RecordBase, state.RootNpcFormID,
                                                     _appliedPresets, _pluginManager,
                                                     AddressOf ResolveLmSkinTemplate,
                                                     AddressOf _ctx.ParseRaceCanonCached,
                                                     _resHeadParts)
    End Function


    ''' <summary>Resolver passed to the overlay helper so it can map an LM SkinTemplate id to
    ''' its full bundle (skin ARMO + face TXST + head/headRear HDPT). Nothing if the id isn't
    ''' in the loaded template cache — caller treats that as "no override".</summary>
    Private Function ResolveLmSkinTemplate(templateId As String) As LmSkinTemplate
        ' ⛔ LA BUSQUEDA VIVE EN `LmSkinTemplateLoader`, no aca. Estaba escrita a mano en este
        ' metodo, otra vez en `BakeAllRunner` y una tercera en la sede nueva: tres dueños de "¿que
        ' plantilla es este id?". El catalogo lo sigue teniendo este formulario --es suyo, lo recarga
        ' con los plugins-- pero la PREGUNTA es una sola.
        Return _resolverLmSkin(templateId)
    End Function

    ''' <summary>Friend wrapper so EditBody / EditFace can invoke
    ''' <see cref="NpcRecordOverlay.MaterializeLmTemplateBundleToPreset"/> with a delegate to this
    ''' MainForm's resolver. Same Function reference — just exposed at Friend scope.</summary>
    Friend Function ResolveLmSkinTemplate_Friend(templateId As String) As LmSkinTemplate
        Return ResolveLmSkinTemplate(templateId)
    End Function

    ''' <summary>pre-S7 paso 6: the state on screen for <paramref name="rootNpcFormID"/>: the one of <paramref name="host"/>, else the main
    ''' view's (an editor's host is born without one: EditFace_Form creates it in Shown and renders right after, and what the user had
    ''' on screen when pressing Edit is the main preview); Nothing if neither shows it (it demands LastRenderedState.RootNpcFormID = root).</summary>
    Private Function EstadoMostrado(rootNpcFormID As UInteger, host As NpcRenderHost) As NPCVisualState
        Return HostQueMuestra(rootNpcFormID, host)?.LastRenderedState
    End Function

    ''' <summary>The host whose published state is <paramref name="rootNpcFormID"/>'s: <paramref name="host"/> itself, else the main view's
    ''' (an editor's host is born with LastRenderedState = Nothing, and what the user had on screen when opening it is the main view's).
    ''' The one rule <see cref="EstadoMostrado"/> (the anchor) and <see cref="AtuendoMostrado"/> (the outfit, §3t) read.</summary>
    Private Function HostQueMuestra(rootNpcFormID As UInteger, host As NpcRenderHost) As NpcRenderHost
        For Each h In {host, _renderHost}
            If h Is Nothing OrElse h.IsDisposed Then Continue For
            Dim st = h.LastRenderedState
            If st IsNot Nothing AndAlso st.RootNpcFormID = rootNpcFormID Then Return h
        Next
        Return Nothing
    End Function

    ''' <summary>El resolvedor de hoja de lista nivelada para la cadena de <paramref name="raizPedida"/>: la forma
    ''' que piden los caminantes (`Func(ranura, lista) -> hoja`, pre-S7 paso 6d, rv6-09), con la raiz ya atada. Ver
    ''' <see cref="ResolveLvlnPick_Friend"/>.</summary>
    Friend Function HojaDeListaPara(raizPedida As UInteger) As Func(Of NPC_TemplateCategory, UInteger, UInteger)
        Return Function(ranura As NPC_TemplateCategory, lista As UInteger) ResolveLvlnPick_Friend(raizPedida, ranura, lista)
    End Function

    ''' <summary>pre-S7 paso 6d (rv-82, RENDER == BAKE; propuesta §2.10.4): the elections of the view for the chain of
    ''' <paramref name="raizPedida"/> (the leaf of each slot and the List level, the legendary, the combination with its context, the worn
    ''' ARMO's), copied from the state published for THAT root by the ONE function that builds an anchor from a state
    ''' (<see cref="NpcStateResolver.LeveledLeafPin.DelEstado"/>); Nothing for an NPC that is not on screen (the policy without a screen,
    ''' LecturaDeCadena.Resuelta).</summary>
    Friend Function EleccionesDeLaVistaPara(raizPedida As UInteger) As NpcStateResolver.LeveledLeafPin
        ' «Hornear lo que se veia al editar» 2.4: the one reading order (VistaPara) - the anchor of a pending NPC, else the screen
        Dim v = VistaPara(raizPedida)
        If v.Anclada IsNot Nothing Then Return PinDeLaVista(v.Anclada.Pin)
        If v.Mostrado Is Nothing Then Return Nothing
        Return PinDeLaVista(NpcStateResolver.LeveledLeafPin.DelEstado(v.Mostrado))
    End Function

    ''' <summary>«Hornear lo que se veia al editar» (propuesta_edicion_variante.md 2.4): THE ONE READING ORDER of the view of a root. A pending
    ''' NPC with an anchor: the anchor (with the NPC on screen it IS the screen: the last publication wrote it, 2.3.1); else the state on
    ''' screen of that root (<see cref="EstadoMostrado"/>); else nothing (the policy without a screen). <see cref="EleccionesDeLaVistaPara"/>,
    ''' <see cref="ResolveLvlnPick_Friend"/> and <see cref="LecturaDeHorneado"/> read it.</summary>
    Private Function VistaPara(raiz As UInteger) As (Anclada As VistaDeRaiz, Mostrado As NPCVisualState)
#If DEBUG Then
        ' mutant variant-guarda-la-raiz (EstadoAbGate --variant-guardar R1/R2): the save takes the list's own leaf - no anchor, no screen
        If NpcGateMutant.Activo("variant-guarda-la-raiz") Then Return (Nothing, Nothing)
#End If
        Dim v = AnclaDe(raiz)
        If v IsNot Nothing Then Return (v, Nothing)
        Dim st = EstadoMostrado(raiz, _renderHost)
#If DEBUG Then
        ' mutant guarda-con-la-vista-de-B (EstadoAbGate --variant-guardar, R1): the view of whoever is on screen, whatever the root
        If NpcGateMutant.Activo("guarda-con-la-vista-de-B") AndAlso st Is Nothing Then st = _renderHost?.LastRenderedState
#End If
        Return (Nothing, st)
    End Function

    ''' <summary>The elections a view gives to a reading (the pin of <see cref="VistaPara"/> or of the bake's copy).</summary>
    Private Shared Function PinDeLaVista(pin As NpcStateResolver.LeveledLeafPin) As NpcStateResolver.LeveledLeafPin
#If DEBUG Then
        ' mutant bake-sin-legendaria (6d, [render-igual-bake]): the bake's reading loses the anchored legendary (LecturaDeHorneado without
        ' the legendary of the published state)
        If NpcGateMutant.Activo("bake-sin-legendaria") AndAlso pin.Legendaria <> 0UI Then
            pin = New NpcStateResolver.LeveledLeafPin(pin.OtEleccion,
                                                      pin.EleccionesDeRopa.ToDictionary(Function(kv) kv.Key, Function(kv) kv.Value),
                                                      pin.HojasPorRanura.ToDictionary(Function(kv) kv.Key, Function(kv) kv.Value),
                                                      pin.Contexto, 0UI, pin.NivelDeLista,
                                                      pin.ContextoLlkcDeRopa.ToDictionary(Function(kv) kv.Key, Function(kv) kv.Value))
        End If
#End If
        Return pin
    End Function

    ''' <summary>«Hornear lo que se veia al editar» 2.4: THE leaf a view gives to a list asked by a slot - the leaf of THAT slot and, if that slot
    ''' did not draw the list, the one of the resolution's map (NpcStateResolver.HojaDeLaResolucion, the seat the render walks with); a list the
    ''' view did not touch, or no view (<paramref name="hojasPorRanura"/> Nothing), the policy without a screen. Shared by
    ''' <see cref="ResolveLvlnPick_Friend"/> and the bake's frozen reading (<see cref="LecturaDeHorneado"/>).</summary>
    Private Shared Function HojaDeLaVista(hojasPorRanura As IReadOnlyDictionary(Of Integer, (Lista As UInteger, Hoja As UInteger)),
                                          hojasPorLista As IReadOnlyDictionary(Of UInteger, UInteger),
                                          ranura As NPC_TemplateCategory, lvlnFormID As UInteger, pm As PluginManager) As UInteger
        If lvlnFormID = 0UI Then Return 0UI
        If hojasPorRanura Is Nothing Then Return NpcTemplateHelpers.HojaSinPantalla(pm)(ranura, lvlnFormID)
        Dim ranuraLeida = ranura
#If DEBUG Then
        ' mutant hoja-sin-ranura (6d, [ranura-igual-bake]): the seat gives the leaf of Traits for every slot (the signature of before 6d)
        If NpcGateMutant.Activo("hoja-sin-ranura") Then ranuraLeida = NPC_TemplateCategory.Traits
        ' mutant variant-guarda-otra-ranura (EstadoAbGate --variant-guardar R0): with «Calc For Each», every slot takes the first slot's leaf
        If NpcGateMutant.Activo("variant-guarda-otra-ranura") AndAlso hojasPorRanura.Count > 0 Then ranuraLeida = CType(hojasPorRanura.Keys.Min(), NPC_TemplateCategory)
#End If
        Dim mapa = hojasPorLista
#If DEBUG Then
        ' mutant pick-sin-mapa (§3r, EstadoAbGate --g18 R7-2): the app does not read the resolution's map (a list asked deeper in a leaf's
        ' chain falls to the policy without a screen)
        If NpcGateMutant.Activo("pick-sin-mapa") Then mapa = Nothing
#End If
        Dim hoja As UInteger
        If NpcStateResolver.HojaDeLaResolucion(hojasPorRanura, mapa, ranuraLeida, lvlnFormID, hoja) <> NpcStateResolver.OrigenDeLaHoja.Ninguno Then
            Return hoja
        End If
        ' Una lista que la vista no toco (ni una ranura de la raiz ni las cadenas de Traits e Inventory que dibujo): no hay eleccion de
        ' vista para ella, la politica sin pantalla, UN solo lugar (propuesta §2.10.4, rv-82).
        Return NpcTemplateHelpers.HojaSinPantalla(pm)(ranura, lvlnFormID)
    End Function

#If DEBUG Then
    ''' <summary>⛔ Contador de arnes (RONDA 20b, D2): copias congeladas que armo <see cref="LecturaDeHorneado"/>. Lo lee y lo
    ''' pone en cero un arnes (`EstadoAbGate --g18`): tiene que sumar EXACTAMENTE los NPC con edicion en la sesion por
    ''' lectura (congelar la cache entera no cambia la salida y costaria una copia por NPC cargado). La app no lo consulta.</summary>
    Friend CopiasDeLecturaDeHorneadoParaArnes As Long = 0L
#End If

    ''' <summary>⛔⛔⛔ RONDA 20b (D2): LA LECTURA CON LA QUE HORNEA LA APP. Los tres horneados de la GUI (Build CharGen de uno,
    ''' de la seleccion y el del guardado) y la reconstruccion de morfos de SSE resuelven el NPC y su cadena con ESTO, asi que
    ''' ven las ediciones de la sesion igual que el render -- antes re-parseaban del plugin y el `.nif`/`.dds` salian con la
    ''' raza y la cara VIEJAS de una plantilla editada.
    ''' <para>⛔ SE ARMA EN EL HILO DE UI, ANTES del `Task.Run`: el horneado corre en otro hilo y el NPC Editor muta la
    ''' instancia cacheada en el de UI. Por eso para cada NPC con edicion en la sesion (`_npcRecordOverrides`) la lectura
    ''' lleva una COPIA CONGELADA de la instancia de la cache, nunca la instancia viva; para cualquier otro FormID, el parse
    ''' puro del plugin (`NpcRecordOverlay.GetParsedNpc`), que no toca la cache desde otro hilo.</para>
    ''' <para>La hoja de lista es la de la app (`HojaDeListaPara`), la misma que se pasaba suelta.</para></summary>
    Friend Function LecturaDeHorneado() As LecturaDeCadena
        Dim congeladas As New Dictionary(Of UInteger, NPC_Data)
        For Each fid In _npcRecordOverrides.Keys
            Dim copia = _ctx.GetParsedNpc(fid)?.Copia()
            If copia Is Nothing Then Continue For
            congeladas(fid) = copia
#If DEBUG Then
            Threading.Interlocked.Increment(CopiasDeLecturaDeHorneadoParaArnes)
#End If
        Next
        Dim pm = _pluginManager
        ' «Hornear lo que se veia al editar» 2.5 (hl-03): the VIEWS copied now, as the records above - every anchor of a pending NPC and the
        ' root on screen, by the one reading order (VistaPara) -, and the bake reads ONLY this copy: nothing of the window is read from the
        ' bake's thread (before, HojaPara -> ResolveLvlnPick_Friend read _renderHost.LastRenderedState from Task.Run / Parallel.ForEach). A
        ' VistaDeRaiz is immutable: the copy is of references.
        Dim vistas As New Dictionary(Of UInteger, VistaDeRaiz)
        Dim raices As New List(Of UInteger)
        SyncLock _vistasAlEditar
            raices.AddRange(_vistasAlEditar.Keys)
        End SyncLock
        Dim enPantalla = _renderHost?.LastRenderedState
        If enPantalla IsNot Nothing Then raices.Add(enPantalla.RootNpcFormID)
        For Each r In raices.Distinct()
            Dim v = VistaPara(r)
            If v.Anclada IsNot Nothing Then
                vistas(r) = v.Anclada
            ElseIf v.Mostrado IsNot Nothing Then
                vistas(r) = VistaDeRaiz.DelEstado(v.Mostrado, Nothing)
            End If
        Next
        Dim otraRaiz As VistaDeRaiz = Nothing
#If DEBUG Then
        ' mutant guarda-con-la-vista-de-B (R1): another root takes the view of whoever is on screen
        If NpcGateMutant.Activo("guarda-con-la-vista-de-B") AndAlso enPantalla IsNot Nothing Then otraRaiz = VistaDeRaiz.DelEstado(enPantalla, Nothing)
#End If
        Dim vistaDe = Function(r As UInteger) As VistaDeRaiz
                          Dim v As VistaDeRaiz = Nothing
#If DEBUG Then
                          ' mutant horneado-lee-en-vivo (EstadoAbGate --variant-guardar [copia-congelada]): the bake reads the views live
                          If NpcGateMutant.Activo("horneado-lee-en-vivo") Then
                              Dim vivo = VistaPara(r)
                              Return If(vivo.Anclada, If(vivo.Mostrado Is Nothing, Nothing, VistaDeRaiz.DelEstado(vivo.Mostrado, Nothing)))
                          End If
#End If
                          If vistas.TryGetValue(r, v) Then Return v
                          Return otraRaiz
                      End Function
        Return New LecturaDeCadena With {
            .PluginManager = pm,
            .Leer = Function(f As UInteger) As NPC_Data
                        Dim c As NPC_Data = Nothing
                        If congeladas.TryGetValue(f, c) Then Return c
                        Return NpcRecordOverlay.GetParsedNpc(f, pm)
                    End Function,
            .HojaPara = Function(raiz As UInteger) As Func(Of NPC_TemplateCategory, UInteger, UInteger)
                            Return Function(ranura As NPC_TemplateCategory, lista As UInteger) As UInteger
                                       Dim v = vistaDe(raiz)
                                       Return HojaDeLaVista(v?.Pin.HojasPorRanura, v?.HojasPorLista, ranura, lista, pm)
                                   End Function
                        End Function,
            .EleccionesPara = Function(raiz As UInteger) As NpcStateResolver.LeveledLeafPin
                                  Dim v = vistaDe(raiz)
                                  Return If(v Is Nothing, Nothing, PinDeLaVista(v.Pin))
                              End Function}
    End Function

#If DEBUG Then
    ''' <summary>⛔ Contador de arnes (RONDA 8, rev-26): llamadas a <see cref="ResolveLvlnPick_Friend"/>. Solo lo lee y
    ''' lo pone en cero un arnes (`EstadoAbGate --costo-panel`); la app no lo consulta.</summary>
    Friend LlamadasResolveLvlnPickParaArnes As Long = 0L
#End If

    ''' <param name="raizPedida">⛔⛔ EL NPC CUYA CADENA SE ESTA CAMINANDO (punto 10, DECISIONES 14-sep). Antes esta
    ''' funcion no lo recibia y tomaba la raiz del PREVIEW PRINCIPAL para cualquier pedido: el horneado por lote,
    ''' el guardado de otros NPC o el editor de un NPC distinto del que esta en pantalla recibian la hoja que se
    ''' mostraba para OTRO actor si casualmente era entrada de la misma lista. La hoja en pantalla vale solo para
    ''' el NPC en pantalla; los demas, su camino de siempre (`leaves(0)`).</param>
    ''' <param name="ranura">⛔⛔ pre-S7 paso 6d (rv6-09): LA RANURA QUE PIDE LA LISTA (el bucket dueño del puntero). Con «Calc For Each
    ''' Template» (ACBS bit 9) cada ranura tira aparte (0x140309E33..E44 / 0x140309F35..F44; P6-5), asi que la misma lista puede tener
    ''' hojas distintas en dos ranuras del estado publicado (LvlRaiderDog 1AF06C: Traits EncRaiderDog01, Base Data EncRaiderDog01Vicious):
    ''' la respuesta es la hoja de ESA ranura.</param>
    Friend Function ResolveLvlnPick_Friend(raizPedida As UInteger, ranura As NPC_TemplateCategory, lvlnFormID As UInteger) As UInteger
#If DEBUG Then
        LlamadasResolveLvlnPickParaArnes += 1
#End If
        If lvlnFormID = 0UI Then Return 0UI

        ' ⛔ El estado publicado de ESTA raiz (`EstadoMostrado` exige `RootNpcFormID = raiz`): un NPC que no es el de la pantalla no
        ' tiene eleccion de vista y va por la politica sin pantalla (decision del 5-dic; propuesta §2.10.4, rv-82). «Hornear lo que se veia
        ' al editar» 2.4: salvo un NPC con edicion pendiente, que tiene la vista que se le anoto (VistaPara, el orden unico).
        ' pre-S7 paso 6d (rv6-09) y §3r (rev6-26): la hoja de LA RANURA (la que el estado publicado sorteo en el orden de las 13 ranuras,
        ' NpcStateResolver.SortearRanuras) y, si esa ranura no sorteo esta lista, la del MAPA de la resolucion publicada
        ' (NPCVisualState.HojasPorLista: la lista que sorteo otra ranura o la que se pidio mas adentro de la cadena de una hoja y se sorteo
        ' una vez, 0x140309E4E), por LA MISMA sede que usa el render al caminar (HojaDeLaVista -> NpcStateResolver.HojaDeLaResolucion).
        Dim v = VistaPara(raizPedida)
        If v.Anclada IsNot Nothing Then Return HojaDeLaVista(v.Anclada.Pin.HojasPorRanura, v.Anclada.HojasPorLista, ranura, lvlnFormID, _pluginManager)
        If v.Mostrado Is Nothing Then Return NpcTemplateHelpers.HojaSinPantalla(_pluginManager)(ranura, lvlnFormID)
        Return HojaDeLaVista(v.Mostrado.HojasPorRanura, v.Mostrado.HojasPorLista, ranura, lvlnFormID, _pluginManager)
    End Function

    ''' <summary>Per-layer clone — delegates to the canonical helper.</summary>
    Private Function CloneFaceTint(tl As LooksmenuLoader.CapaDeTintePreset) As LooksmenuLoader.CapaDeTintePreset
        Return LooksmenuLoader.CloneFaceTintLayer(tl)
    End Function


    ' NPC-record scalar/list override (NPC Editor) — storage + save apply
    ' =====================================================================

    ''' <summary>Return the NPC's authored record override, or Nothing when none exists. Used by the NPC Editor
    ''' to MERGE a new edit into the accumulated override (so successive edits latch, e.g. TraitsChanged).</summary>
    Friend Function TryGetNpcRecordOverride(npcFormID As UInteger) As NpcRecordOverride
        Dim ov As NpcRecordOverride = Nothing
        _npcRecordOverrides.TryGetValue(npcFormID, ov)
        Return ov
    End Function

    ''' <summary>⛔ De sesión, no persistente: el usuario ya vio el aviso y dijo que no se lo repitan HOY.
    ''' No se guarda en disco a propósito — una preferencia persistente para un aviso de pérdida de herencia
    ''' es un aviso que nadie vuelve a ver nunca.</summary>
    Private _noAvisarDesprendimiento As Boolean = False

#If DEBUG Then
    ''' <summary>⛔ LA COSTURA DE CONFIRMACIÓN del desprendimiento. Devuelve True = «sí, desprendelo».
    ''' <para>Existe porque sin ella <see cref="AutorearOverlay"/> —que es la sede de TODA la ley del
    ''' desprendimiento— no se puede ejercitar: abre un modal y un arnés se queda colgado. Con eso, `G15` (el
    ''' invariante en sus seis momentos) y `G12` no se podían escribir, y una ley sin gate es una ley que se
    ''' rompe en silencio.</para>
    ''' <para>⛔ Lo que se sustituye es la RESPUESTA DEL USUARIO, no la ley: con la costura en «sí» el camino
    ''' que corre es EXACTAMENTE el de producción cuando el usuario aprieta Yes. Una costura que cambiara la
    ''' conducta haría que el gate midiera otra cosa.</para>
    ''' <para>Nothing = el diálogo real. Es el default y el único valor que usa la app.</para></summary>
    Friend ConfirmarDesprendimientoParaArnes As Func(Of String, Boolean) = Nothing
#End If

    ''' <summary>⛔⛔ LA PUERTA DEL DESPRENDIMIENTO, y es UNA. Instala el overlay que el usuario authoreó y, si
    ''' con eso cambió alguna categoría que este NPC HEREDA, lo desprende: materializa el bucket Traits sobre la
    ''' caché viva, baja el bit y registra el snapshot congelado de la cadena.
    '''
    ''' <para>⛔ La puerta se define por PROPIEDAD, no por enumeración: «cualquier escritura que CAMBIE una
    ''' categoría de <c>DesprendePorTraits</c> en el overlay del root de un heredero». Un censo por enumeración ya
    ''' se comió una puerta entera —el Load de LooksMenu/RaceMenu— porque preguntó «¿quién latchea?» en vez de
    ''' «¿quién escribe una categoría heredable?». Por eso la detección vive acá adentro y usa el predicado de
    ''' la tabla de canales, no una lista de sitios.</para>
    '''
    ''' <para>⛔ TODAS las categorías heredables viven en el bucket Traits (bit 0), así que un solo
    ''' desprendimiento las cubre: no hay una lista de bits que mantener sincronizada.</para>
    '''
    ''' <para>⛔ Falla CERRADO y con ROLLBACK: si la cadena no resuelve, se restaura el overlay anterior y se
    ''' devuelve el motivo. Dejar el overlay puesto sin desprender sería peor que no hacer nada — el usuario
    ''' vería su edición y el motor se la pisaría al cargar.</para></summary>
    ''' <param name="anterior">El overlay que había ANTES. Es el que se compara y el que se restaura.</param>
    ''' <returns>Nothing si todo salió bien (haya desprendido o no). El motivo, si hubo que hacer rollback.</returns>
    ''' <param name="cambioExtra">El nombre de un canal HEREDABLE que el usuario cambio y que NO viaja en el
    ''' overlay. Hoy es uno solo: la ALTURA (NAM6/NAM4), que vive en el `NpcRecordOverride`. Entra por aca en
    ''' vez de tener su propia puerta porque ⛔ el desprendimiento tiene UNA sede: cuando la altura
    ''' latcheaba por su cuenta, el usuario podia decir que NO al aviso, ver el cartel "Changes not applied"
    ''' y guardar igual un NPC desprendido -- bytes que habia rechazado.</param>
    ''' <param name="desprendio">True cuando el NPC DEJO DE HEREDAR en esta llamada. ⛔ El llamador que no
    ''' re-renderiza tiene que mirarlo: desprender MUTA el record cacheado -- baja el bit y le copia el bucket
    ''' del terminal -- y el cuadro que quedo en pantalla es el de ANTES.</param>
    Friend Function AutorearOverlay(npcFormID As UInteger,
                                    nuevo As LooksmenuLoader.LooksmenuPreset,
                                    anterior As LooksmenuLoader.LooksmenuPreset,
                                    Optional ByRef desprendio As Boolean = False,
                                    Optional ByRef deshacer As Action = Nothing,
                                    Optional cambioExtra As String = Nothing) As String
        desprendio = False
        deshacer = Nothing
        If nuevo Is Nothing Then
            _appliedPresets.Remove(npcFormID)
        Else
            _appliedPresets(npcFormID) = nuevo
        End If

        Dim npc = _ctx.GetParsedNpc(npcFormID)
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return Nothing
        ' ⛔⛔ DOS BUCKETS PASAN POR ESTA PUERTA, no uno. El overlay tambien lleva los ATUENDOS, y el
        ' motor los copia bajo Inventory (SSE 0x1403C2022/0x1403C2030, FO4 0x14065819B/0x1406581A9), no bajo
        ' Traits. La puerta solo miraba Traits, asi que Load, Paste y Edit Outfit dejaban un atuendo escrito
        ' sobre un heredero de Inventory y el motor se lo pisaba al cargar. Una confirmacion, una foto y un
        ' deshacer para las dos categorias: el mismo rollback, no uno por puerta.
        Dim heredaTraits = NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags,
                                                              NPC_TemplateCategory.Traits)
        Dim cambioInventory = CambioDeAtuendoSobreLaBase(npc, nuevo)
        If Not heredaTraits AndAlso cambioInventory Is Nothing Then Return Nothing

        ' ⛔ SIN AUTORIA NO HAY NADA QUE PROTEGER. Quitarle el overlay a un heredero lo devuelve a
        ' mostrar lo del terminal, que es exactamente lo que el motor hace con el bit arriba: no hay
        ' ninguna edicion que el bit 0 pueda pisar, asi que no se desprende a nadie.
        If nuevo Is Nothing AndAlso cambioExtra Is Nothing Then Return Nothing

        Dim esSse = (Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim)

        ' ⛔⛔ LA CADENA SE CAMINA UNA VEZ, Y ACA. Se necesita ANTES de comparar porque la comparacion
        ' es contra lo que el NPC MUESTRA, y lo que muestra un heredero sale del terminal. La misma
        ' resolucion se congela mas abajo: una sola respuesta para la cadena, como en el resto de la ola.
        Dim resol As NpcTemplateMaterializer.TraitsResolution = Nothing
        Dim guardarResol As Boolean = False
        Dim motivo As String = Nothing
        Dim resolvio As Boolean = True
        If heredaTraits Then
            resolvio = ResolverParaDesprendimiento(npcFormID, NPC_TemplateCategory.Traits,
                                                   resol, guardarResol, motivo)
        End If

        ' ⛔⛔ CONTRA QUE SE COMPARA: contra LO QUE SE VEIA, no contra la autoria de antes.
        ' `PrimerCanalDistinto` con un lado `Nothing` contesta "distinto" sin mirar un valor, y TODO
        ' productor arma un overlay completo -- los editores siembran en su ctor, `BuildFiltered` revierte
        ' las 16 categorias. Con la autoria pelada, un heredero SIN overlay previo disparaba el aviso con
        ' "Edit Body -> OK sin tocar nada", y un Load de solo "BodySlide sliders" -- que ni siquiera es
        ' heredable -- tambien. Peor: decir "No" ahi restauraba `Nothing` y se llevaba puesto lo que el
        ' usuario SI queria. Un overlay que se limita a repetir lo que ya se ve no le cambia nada al motor
        ' y no tiene por que desprender a nadie.
        ' ⛔ Si la cadena NO resuelve no hay de donde sacar lo que se ve: se cae a la comparacion vieja,
        ' que es conservadora (dice "cambio" de mas) y termina en el fallo cerrado de mas abajo. Lo que NO
        ' se hace es fallar cerrado cuando no cambio nada: eso convertiria un OK inocuo en un error.
        ' ⛔⛔ "LO QUE SE VEIA" SALE DE LA BASE, no de una segunda derivacion. Antes esto revertia desde
        ' el terminal con `RevertirLoHeredable`, o sea que caminaba la cadena por segunda vez y aplicaba su
        ' propia mezcla por canal: la puerta comparaba contra algo que NO era lo que estaba en pantalla.
        ' La base ya trae lo heredable de la plantilla Y lo propio de X, asi que un `Revert` normal alcanza.
        Dim dibujoAnterior As LooksmenuLoader.LooksmenuPreset = anterior
        Dim laBase = RecordEfectivoParaAutoria(npcFormID)
        If laBase IsNot Nothing Then
            dibujoAnterior = If(anterior Is Nothing,
                                New LooksmenuLoader.LooksmenuPreset(),
                                LooksmenuLoader.ClonePreset(anterior))
            For Each cat In PresetCategories.AllCategories
                If Not PresetCategories.HeredaPorTraits(cat, esSse) Then Continue For
                If Not PresetCategories.AppliesToGame(cat, esSse) Then Continue For
                PresetCategoryFilter.Revert(dibujoAnterior, cat, laBase, anterior, esSse)
            Next
        End If

        Dim presetEnBlanco As New LooksmenuLoader.LooksmenuPreset()
        Dim cambio As String = Nothing
        ' ⛔⛔ PUNTO 1: LA PREGUNTA ES «¿SE PIERDE LA EDICION?», NO «¿LA COPIA EL BUCKET?». Con el bit 0 arriba
        ' un canal se pierde si el motor lo pisa (`HeredaElCanal`) O si el juego no lo lee porque solo viaja en
        ' el FaceGen horneado, y el FaceGen que se abre es el del ultimo eslabon (SSE 0x1403C2E20, 0x1403BFCA0).
        ' La sede es `PresetCategories.DesprendeElCanal`.
        ' ⛔⛔ SIN excepcion por ACBS 0x04 (DECISIONES 1d): con 0x04 la cara tambien sale del FaceGen (SSE 0x1404335ED,
        ' 0x140433B7C). Aca se leia un `cargaLaCaraEnRuntime` del overlay/record que sacaba las capas de la puerta.
        For Each cat In PresetCategories.AllCategories
            If Not PresetCategories.DesprendePorTraits(cat, esSse) Then Continue For
            If Not PresetCategories.AppliesToGame(cat, esSse) Then Continue For
            If Not heredaTraits Then Exit For
            ' ⛔⛔ UNA CATEGORIA EN LA QUE `nuevo` NO SE DISTINGUE DE UN PRESET EN BLANCO NO ES UNA
            ' AUTORIA. `AplicarOverlay` la PRESERVA,
            ' y para un heredero preservar es quedarse con la del terminal -- o sea, con lo que ya se ve.
            ' Sin esta guarda, al comparar contra el DIBUJO (que trae los `Has*` del terminal en True) un
            ' overlay VACIO "difiere" en todos sus canales y desprende a un NPC al que nadie le authoreo
            ' nada. Defecto que nacio de este mismo cambio: al mover CONTRA QUE se compara, tambien cambio
            ' que cuenta como cambio.
            ' ⛔ El predicado es EL MISMO COMPARADOR contra un preset en blanco, no `MotorEscribe`: aquel
            ' contesta otra pregunta -- "¿el motor escribe esta categoria al cargar un preset?" -- y su
            ' `Case Else` devuelve True, asi que daba por authoreado el `SkinOverride` de un preset vacio.
            ' Usar el comparador que ya existe evita una segunda tabla de "que cuenta como declarar".

            ' ⛔ `soloHeredables`: authorear un canal cuya edicion el juego VE con el bit arriba no desprende
            ' a nadie (FMIN y MRSV de FO4 se aplican en runtime desde X, QueuedHead 0x140652420). Sin este
            ' filtro, tocar la intensidad de morfo facial (FMIN) desprendia un NPC entero.
            ' ⛔⛔ Y EL PREDICADO ES POR VALOR, NO POR DECLARACION -- lo intente cambiar y estaba MAL.
            ' Un revisor observo que al tocar en Fallout solo la intensidad de morfo facial la proyeccion
            ' declara tambien las regiones (con los valores de la base) sin desprender, y yo cambie la puerta
            ' a "declarar es poseer". Eso desprende SIEMPRE: un overlay sembrado declara categorias desde
            ' antes de que el usuario toque nada. Lo cazaron en el acto los quince momentos del invariante y
            ' de la puerta -- "aceptar sin tocar nada" y "el usuario dijo NO" pasaron a desprender.
            ' Declarar una categoria con los MISMOS valores que la base no es tomar posesion: es cargar lo
            ' que ya estaba. Posesion es declararla DISTINTA, que es lo que este predicado mide.
            ' ⛔⛔ LAS DOS PREGUNTAS, EN UNA SEDE. Estaban aca sueltas -- una arriba contra un preset
            ' en blanco y otra contra la base-- y el predicado del tono se copio SOLO la segunda: re-derivaba
            ' con cualquier overlay. Ahora las dos viven en `AutoreaDistintoDeLaBase` y las consumen los dos.
            ' ⛔ Y la primera cuenta la MARCA de un canal heredable: "vaciar a proposito" es la marca
            ' puesta con la lista vacia, que por VALOR es igual a un preset en blanco. Sin eso, borrar todas
            ' las partes de cabeza de un heredero no desprendia, no avisaba, y al guardar se perdia.
            Dim canal = PresetCategoryFilter.AutoreaDistintoDeLaBase(nuevo, cat, laBase, esSse)
            If canal IsNot Nothing Then
                cambio = $"{cat} ({canal})"
                Exit For
            End If
        Next
        ' ⛔ `cambioExtra` es el canal heredable que NO viaja en el overlay -- hoy, la ALTURA. Entra por
        ' la misma puerta en vez de tener la suya: ver el parametro.
        If cambio Is Nothing AndAlso heredaTraits Then cambio = cambioExtra
        If cambio Is Nothing AndAlso cambioInventory Is Nothing Then Return Nothing

        ' ⛔ Recien ACA la cadena tiene que haber resuelto. Antes de saber que algo cambio, no.
        If cambio IsNot Nothing AndAlso Not resolvio Then
            RestaurarOverlay(npcFormID, anterior)
            Return motivo
        End If
        ' ⛔ Inventory: su PROPIA cadena, resuelta UNA vez y congelada, igual que la de Traits.
        Dim resolInv As NpcTemplateMaterializer.TraitsResolution = Nothing
        Dim guardarInv As Boolean = False
        If cambioInventory IsNot Nothing Then
            Dim motivoInv As String = Nothing
            If Not ResolverParaDesprendimiento(npcFormID, NPC_TemplateCategory.Inventory,
                                               resolInv, guardarInv, motivoInv) Then
                RestaurarOverlay(npcFormID, anterior)
                Return motivoInv
            End If
        End If

        ' H-1.10 — el aviso va ACA, en el COMMIT: al abrir todavía no se sabe si el usuario va a cambiar algo,
        ' y avisar por las dudas enseña a apagarlo. En inglés, como toda la UI.
        If Not _noAvisarDesprendimiento Then
            Dim etiqueta = NpcLabelParaAviso(npc, npcFormID)
            Dim siguio As Boolean
#If DEBUG Then
            If ConfirmarDesprendimientoParaArnes IsNot Nothing Then
                ' Camino del ARNES: la misma ley, sin UI. Ver la costura.
                siguio = ConfirmarDesprendimientoParaArnes(etiqueta)
            Else
#End If
                Using dlg As New DetachWarningDialog(etiqueta)
                    siguio = (dlg.ShowDialog(Me) = DialogResult.Yes)
                    If siguio AndAlso dlg.NoVolverAAvisar Then _noAvisarDesprendimiento = True
                End Using
#If DEBUG Then
            End If
#End If
            If Not siguio Then
                RestaurarOverlay(npcFormID, anterior)
                Return "detachment cancelled by the user"
            End If
        End If

        ' ⛔ La cadena YA se resolvio arriba, antes de comparar: `resol` y `guardarResol` son los de esa
        ' unica pasada. Aca habia una SEGUNDA llamada a `ResolverParaDesprendimiento`, y dos respuestas a
        ' la misma pregunta pueden diferir si el arbol cambia entre medio.

        ' ⛔ LA FOTO, antes de tocar nada del record. Materializar MUTA la instancia cacheada -- copia el bucket
        ' del terminal y baja el bit -- y eso NO se deshace solo. Sin la foto, un llamador que quiera volver
        ' atras puede restaurar el overlay y nada mas, y deja al NPC en MEDIO ESTADO: sin overlay y desprendido.
        Dim fotoDelRecord = npc.Record.Copia()
        ' ⛔ `TryGetNpcRecordOverride` devuelve LA INSTANCIA del diccionario, no una copia, y unas líneas más
        ' abajo esta misma función la MUTA. Guardar la referencia y volver a ponerla NO deshace nada: hay que
        ' guardar lo que la puerta va a cambiar, que son exactamente DOS cosas y están a la vista.
        ' ⛔ No se clona el override entero a propósito: clonarlo traería la pregunta de qué es una copia
        ' profunda de cada uno de sus campos, y la respuesta correcta no la necesita nadie acá.
        Dim overrideAnterior = TryGetNpcRecordOverride(npcFormID)
        Dim traitsChangedAntes As Boolean =
            overrideAnterior IsNot Nothing AndAlso overrideAnterior.TraitsChanged
        Dim resolAntes As NpcTemplateMaterializer.TraitsResolution = Nothing
        Dim habiaResolAntes As Boolean =
            overrideAnterior IsNot Nothing AndAlso
            overrideAnterior.MaterializedSources.TryGetValue(NPC_TemplateCategory.Traits, resolAntes)
        Dim inventoryChangedAntes As Boolean =
            overrideAnterior IsNot Nothing AndAlso overrideAnterior.InventoryChanged
        Dim resolInvAntes As NpcTemplateMaterializer.TraitsResolution = Nothing
        Dim habiaResolInvAntes As Boolean =
            overrideAnterior IsNot Nothing AndAlso
            overrideAnterior.MaterializedSources.TryGetValue(NPC_TemplateCategory.Inventory, resolInvAntes)

        ' ⛔⛔ R10 (DECISIONES 1b, rev-11): DESPRENDER UN HEREDERO SSE POR SCULPT O CUSTOM MORPHS NO PUEDE CAMBIARLE LA
        ' CARA. Con el bit 0 arriba la cara que se ve es el FaceGen del ULTIMO eslabon (SSE 0x1403C2E20, 0x1403BFCA0),
        ' horneado con las TINI del TERMINAL; el bit 0 NO copia las TINI (+0x260 no esta entre lo que escribe la copia),
        ' asi que al desprender el record se queda con las PROPIAS del heredero y el horneado con su FormID saldria con
        ' otros tintes. Si el overlay no declara FaceTints, se instalan en el overlay las capas que se veian: las del
        ' terminal CON su overlay (`resol.Source` ya es `SombraDelTerminal`, la misma sombra sobre la que compone
        ' `FaceTintLayerBuilder`). Si el overlay SI declara tintes, mandan los del usuario.
        ' ⛔ Antes de materializar, y sobre la MISMA instancia instalada (identidad del overlay). El deshacer la repone.
        ' ⛔⛔ DECISIONES 1c (rev-17): vale para TODA causa de desprendimiento de Traits, no solo sculpt/custom. La razon
        ' de arriba no depende de QUE canal desprendio: sea partes de cabeza, color de pelo, QNAM, NAM9, altura o lo que
        ' sea, con el bit arriba la cara era la del FaceGen del terminal y al bajarlo el record se queda con sus TINI.
        ' ⛔ Si la causa es un canal que no viaja en el overlay (la altura, `cambioExtra`) y no hay overlay, se instala uno
        ' que solo lleva las capas; el deshacer lo saca (`RestaurarOverlay(anterior)`).
        ' ⛔⛔ RONDA 5 (rev-17): la ley vive en `LlevarTintesVistosAlOverlay`, que tambien consume la otra puerta que baja
        ' el bit 0 (el NPC Editor). Aca solo se la llama. `nuevo` ya esta instalado en `_appliedPresets` (arriba).
        Dim deshacerTintes As Action = Nothing
        If cambio IsNot Nothing Then deshacerTintes = LlevarTintesVistosAlOverlay(npcFormID, resol)

        ' Se materializa sobre la caché VIVA para que el preview refleje el desprendimiento de inmediato, y con
        ' la MISMA resolución que se congela: una sola respuesta para la cadena.
        If cambio IsNot Nothing Then NpcTemplateMaterializer.MakeCategoryOwn(npc, NPC_TemplateCategory.Traits, resol)
        If cambioInventory IsNot Nothing Then NpcTemplateMaterializer.MakeCategoryOwn(npc, NPC_TemplateCategory.Inventory, resolInv)

        Dim ov = TryGetNpcRecordOverride(npcFormID)
        If ov Is Nothing Then ov = New NpcRecordOverride()
        If cambio IsNot Nothing Then
            ov.TraitsChanged = True
            If guardarResol Then ov.MaterializedSources(NPC_TemplateCategory.Traits) = resol
        End If
        If cambioInventory IsNot Nothing Then
            ov.InventoryChanged = True
            If guardarInv Then ov.MaterializedSources(NPC_TemplateCategory.Inventory) = resolInv
        End If
        SetNpcRecordOverride(npcFormID, ov)
        desprendio = True
        ' El deshacer COMPLETO: record + bit (los dos vienen en la foto), override y overlay. Se lo lleva el
        ' llamador que tenga un camino de fallo con intencion de dejar al NPC como estaba.
        deshacer = Sub()
                       npc.Record = fotoDelRecord
                       If deshacerTintes IsNot Nothing Then deshacerTintes()
                       If overrideAnterior IsNot Nothing Then
                           ' Se DESHACE lo que la puerta escribió sobre la instancia, no se re-instala la
                           ' referencia: es el mismo objeto y volver a ponerlo no revierte nada.
                           overrideAnterior.TraitsChanged = traitsChangedAntes
                           If habiaResolAntes Then
                               overrideAnterior.MaterializedSources(NPC_TemplateCategory.Traits) = resolAntes
                           Else
                               overrideAnterior.MaterializedSources.Remove(NPC_TemplateCategory.Traits)
                           End If
                           overrideAnterior.InventoryChanged = inventoryChangedAntes
                           If habiaResolInvAntes Then
                               overrideAnterior.MaterializedSources(NPC_TemplateCategory.Inventory) = resolInvAntes
                           Else
                               overrideAnterior.MaterializedSources.Remove(NPC_TemplateCategory.Inventory)
                           End If
                       End If
                       ' `SetNpcRecordOverride(fid, Nothing)` YA borra la entrada, y con un override que quedó
                       ' vacío la borra también — que es justo lo que hace falta cuando la puerta lo creó.
                       SetNpcRecordOverride(npcFormID, overrideAnterior)
                       RestaurarOverlay(npcFormID, anterior)
                   End Sub
        Return Nothing
    End Function

    ''' <summary>⛔⛔ LA SEDE UNICA del traslado de las TINI vistas (DECISIONES 1b/1c, rev-11/rev-17). La consumen LAS DOS
    ''' puertas que bajan el bit 0 de un heredero: <see cref="AutorearOverlay"/> y el NPC Editor (<c>NpcEditor_Form.OnOk</c>).
    ''' <para>Ley: con el bit 0 arriba la cara que se ve en SSE es el FaceGen del ULTIMO eslabon (0x1403C2E20, 0x1403BFCA0),
    ''' horneado con las TINI del terminal; la copia del bit 0 NO escribe las TINI (+0x260), asi que al bajar el bit el
    ''' record se queda con las PROPIAS. Si el overlay del NPC no declara capas (<c>SkinToneOffset</c> no cuenta: es el
    ''' ajuste del QNAM, que el bit 0 SI copia, SSE 0x1403BE09A), se instalan en el overlay las del terminal CON su overlay
    ''' (<paramref name="resol"/>.Source ya es <c>SombraDelTerminal</c>). Si no hay overlay se instala uno.</para>
    ''' <para>⛔ Se llama ANTES de materializar: mira el bit 0 sobre la cache, que la materializacion baja. FO4: no-op (el
    ''' bit 0 copia TETI).</para></summary>
    ''' <returns>El deshacer (repone las dos propiedades o saca el overlay instalado), o Nothing si no hizo nada.</returns>
    Friend Function LlevarTintesVistosAlOverlay(npcFormID As UInteger,
                                                resol As NpcTemplateMaterializer.TraitsResolution) As Action
        Dim esSse = (Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim)
        If Not esSse Then Return Nothing
        If resol.Source Is Nothing OrElse resol.Source.Record Is Nothing Then Return Nothing
        Dim npc = _ctx.GetParsedNpc(npcFormID)
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return Nothing
        If Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, NPC_TemplateCategory.Traits) Then Return Nothing
        Dim overlay As LooksmenuLoader.LooksmenuPreset = Nothing
        _appliedPresets.TryGetValue(npcFormID, overlay)
        If PresetCategoryFilter.DeclaraLaCategoria(overlay, PresetCategory.FaceTints, esSse, soloHeredables:=False,
                                                   canalesQueNoCuentan:={"SkinToneOffset"}) Then Return Nothing
        Dim instalado = (overlay Is Nothing)
        If instalado Then
            overlay = New LooksmenuLoader.LooksmenuPreset()
            _appliedPresets(npcFormID) = overlay
        End If
        Dim hasAntes = overlay.HasSseTints
        Dim capasAntes = overlay.SseTintLayers
        overlay.SseTintLayers = LooksmenuLoader.CapasDeTinteSseDelRecord(resol.Source.Record)
        overlay.HasSseTints = True
        Dim inst = overlay
        Return Sub()
                   If instalado Then
                       Dim actual As LooksmenuLoader.LooksmenuPreset = Nothing
                       If _appliedPresets.TryGetValue(npcFormID, actual) AndAlso actual Is inst Then _appliedPresets.Remove(npcFormID)
                   Else
                       inst.HasSseTints = hasAntes
                       inst.SseTintLayers = capasAntes
                   End If
               End Sub
    End Function

    ''' <summary>⛔⛔ Si el overlay authorea un ATUENDO distinto del que el bucket Inventory ya le da al NPC.
    ''' <para>Es la pregunta de la puerta para Inventory, y compara contra la BASE --el terminal de la cadena
    ''' de Inventory-- igual que Traits compara contra la suya: repetir el atuendo que ya se ve no es authorear.
    ''' Un override en 0 significa "sin atuendo" y cuenta como valor (una base sin DOFT tambien vale 0).</para>
    ''' <para>Devuelve Nothing si el NPC no hereda Inventory o si no hay cambio; si no, el canal para el log.</para></summary>
    Private Function CambioDeAtuendoSobreLaBase(npc As NPC_Data, nuevo As LooksmenuLoader.LooksmenuPreset) As String
        If nuevo Is Nothing OrElse npc Is Nothing OrElse npc.Record Is Nothing Then Return Nothing
        If Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags,
                                                  NPC_TemplateCategory.Inventory) Then Return Nothing
        If Not nuevo.DefaultOutfitFormIDOverride.HasValue AndAlso
           Not nuevo.SleepOutfitFormIDOverride.HasValue Then Return Nothing
        Dim base = NpcTemplateMaterializer.ResolveEffectiveSourceForEditor(npc, NPC_TemplateCategory.Inventory,
                                                                          AddressOf _ctx.GetParsedNpc,
                                                                          HojaDeListaPara(npc.FormID), NpcTemplateHelpers.FirmaDeRecord(_pluginManager))
        If base Is Nothing OrElse base.Record Is Nothing Then base = npc
        If nuevo.DefaultOutfitFormIDOverride.HasValue AndAlso
           nuevo.DefaultOutfitFormIDOverride.Value <> base.Record.DefaultOutfit Then Return "Outfit (DOFT)"
        If nuevo.SleepOutfitFormIDOverride.HasValue AndAlso
           nuevo.SleepOutfitFormIDOverride.Value <> base.Record.SleepingOutfit Then Return "Outfit (SOFT)"
        Return Nothing
    End Function

    ''' <summary>El rollback del overlay. ⛔ Cuando NO había overlay antes se hace <c>Remove</c>, nunca
    ''' <c>= Nothing</c>: hay lectores que usan la PRESENCIA DE LA CLAVE, no el valor —el filtro del menú Reset
    ''' hace <c>ContainsKey</c> y el sidecar ITERA el diccionario—, así que un <c>Nothing</c> alojado deja al NPC
    ''' marcado como «tiene overlay» para siempre.</summary>
    Private Sub RestaurarOverlay(npcFormID As UInteger, anterior As LooksmenuLoader.LooksmenuPreset)
        If anterior Is Nothing Then
            _appliedPresets.Remove(npcFormID)
        Else
            _appliedPresets(npcFormID) = anterior
        End If
    End Sub

    Private Function NpcLabelParaAviso(npc As NPC_Data, npcFormID As UInteger) As String
        Dim nombre = If(npc IsNot Nothing AndAlso npc.Record IsNot Nothing, NombreEfectivo(npc), "")
        If String.IsNullOrEmpty(nombre) AndAlso npc IsNot Nothing Then nombre = npc.EditorID
        Return If(String.IsNullOrEmpty(nombre), $"0x{npcFormID:X8}", $"{nombre} (0x{npcFormID:X8})")
    End Function

    ''' <summary>LA SEDE del desprendimiento, para las puertas que NO son el NPC Editor (que tiene su propio
    ''' preflight sobre la lista de categorías que cambió). Resuelve la cadena de UNA categoría con el árbol que
    ''' el usuario está mirando y devuelve la resolución CONGELADA que hay que guardar en el override.
    '''
    ''' <para>⛔ Falla CERRADO: si la cadena no resuelve devuelve False y el llamador NO tiene que latchear
    ''' nada. Latchear sin snapshot deja un override que el guardado va a rechazar — el usuario vería su edición
    ''' aceptada en pantalla y el Save fallaría después, sin poder relacionar las dos cosas.</para>
    ''' <para>⛔ Un NPC que NO hereda la categoría devuelve True SIN resolución: no hay nada que congelar, y el
    ''' guardado tampoco va a buscarla — su guarda de bandera lo saltea antes de mirar el snapshot.</para></summary>
    ''' <returns>False = la cadena no resuelve; <paramref name="motivo"/> trae el texto para el usuario.</returns>
    Friend Function ResolverParaDesprendimiento(npcFormID As UInteger,
                                                cat As NPC_TemplateCategory,
                                                ByRef resol As NpcTemplateMaterializer.TraitsResolution,
                                                ByRef hayQueGuardarla As Boolean,
                                                ByRef motivo As String) As Boolean
        resol = Nothing
        hayQueGuardarla = False
        motivo = Nothing
        Dim npc = _ctx.GetParsedNpc(npcFormID)
        If npc Is Nothing OrElse npc.Record Is Nothing Then
            motivo = $"NPC 0x{npcFormID:X8}: the record could not be read."
            Return False
        End If
        If Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, cat) Then Return True

        Dim probe = NpcTemplateMaterializer.ProbeCategoryOwn(npc, cat, AddressOf _ctx.GetParsedNpc,
                                                             HojaDeListaPara(npcFormID), NpcTemplateHelpers.FirmaDeRecord(_pluginManager))
        If probe.Outcome = NpcTemplateMaterializer.MaterializeOutcome.Unresolvable OrElse
           probe.Outcome = NpcTemplateMaterializer.MaterializeOutcome.UnsupportedCategory Then
            motivo = $"Cannot make {NpcManagerFormat.GetTemplateCategoryLabel(cat)} editable because its " &
                     $"template chain could not be resolved. Details: {probe.LogReason}"
            Return False
        End If
        resol = NpcTemplateMaterializer.CongelarResolucion(probe)
        ' ⛔⛔ SE CONGELA EL TERMINAL CON SU OVERLAY, no crudo. El aviso del desprendimiento promete
        ' *"it keeps a copy of what you are seeing now"*, y lo que se ve de un terminal que tiene overlay
        ' propio en la sesion -- porque el usuario le cargo un preset a EL-- es el terminal CON ese overlay.
        ' Congelandolo crudo, la siembra de X no coincidia con lo que X mostraba y, al aceptar, la cara de X
        ' saltaba a la version VIEJA del terminal.
        ' ⛔ El motor no tiene opinion sobre un overlay que todavia no se guardo, asi que la ley la pone el
        ' contrato de la app. Y va ACA porque esta es LA sede que congela: `RecordEfectivoParaAutoria` usa
        ' esta misma resolucion, asi que la siembra y el snapshot no pueden separarse.
        ' ⛔⛔ POR LA SEDE. Aca habia una COPIA de `SombraDelTerminal` escrita linea por linea, y el
        ' doc de la sede decia que tenia tres lectores incluido el congelado -- que en realidad no la
        ' leia. Lo delato una mutacion: rompi la SEDE y este momento siguio verde; rompiendo ESTA copia se
        ' puso rojo. Dos dueños de «el terminal con su overlay».
        If resol.Source IsNot Nothing Then
            Dim conOverlay = SombraDelTerminal(resol.Source)
            If conOverlay IsNot Nothing Then resol.Source = conOverlay
        End If
        hayQueGuardarla = True
        Return True
    End Function

    ''' <summary>⛔⛔ EL RECORD EFECTIVO de un NPC para SEMBRAR un editor o FILTRAR un preset: para un
    ''' heredero es su propio record con el bucket Traits YA COPIADO del terminal -- o sea, exactamente lo que
    ''' el motor deja en memoria al cargarlo. Para un no heredero es su record tal cual.
    '''
    ''' <para>⛔ POR QUE NO ALCANZA EL RECORD PROPIO. Con el bit 0 de ACBS Template Flags arriba el motor le
    ''' PISA al heredero cada campo del bucket, y lo hace INCONDICIONALMENTE: medido en FO4 sobre MWGT
    ''' (0x140658359-0x140658379: tres `mov` de [rcx+0x278/0x27C/0x280] a [r14+0x210/0x214/0x218], sin un
    ''' test) y en SSE sobre NAM6/NAM7/WNAM/ANAM (0x1403C2146, 0x1403C2152, 0x1403C215E, 0x1403C216C, cuatro
    ''' copias seguidas sin un salto). Los bytes propios del heredero en esos campos son LETRA MUERTA: no se
    ''' ven nunca. Sembrar un editor de ahi le muestra al usuario valores que el juego no usa, y -- lo caro --
    ''' le hace declarar `Has*` sobre listas VACIAS: al desprender, ese overlay vacio-pero-declarado le BORRA
    ''' al record los TETI/MSDK/FMRS que la materializacion le acaba de copiar. El dialogo promete "keeps a
    ''' copy of what you are seeing now" y el resultado era una cara plana y sin tinte.</para>
    '''
    ''' <para>⛔ Se construye con <see cref="NpcTemplateMaterializer.MakeCategoryOwn"/>, que YA es la
    ''' transcripcion de la tabla del bucket: no nace una segunda ley que mantener sincronizada. Y por eso
    ''' mismo las categorias que el bucket NO copia (FMRI/FMRS, MRSV) quedan con el valor PROPIO de X, que es
    ''' lo que el motor tambien le deja.</para>
    '''
    ''' <para>Cadena que no resuelve ==> se devuelve el record propio. No es un atajo: sin terminal no hay de
    ''' donde copiar, y el motor en esa situacion tampoco copia nada.</para></summary>
    ''' <param name="propio">El parse que el llamador ya tiene, para no re-parsear. Nothing ==> se pide.</param>
    Friend Function RecordEfectivoParaAutoria(rootFid As UInteger,
                                              Optional propio As NPC_Data = Nothing) As NPC_Data
        ' ⛔⛔ LA PREGUNTA SE CONTESTA SOBRE UN SOLO RECORD, Y ES LA CACHE. Aca se miraba la bandera
        ' sobre `propio` -- el parse FRESCO del plugin que le pasa Edit Face, con el bit ARRIBA-- mientras
        ' `ResolverParaDesprendimiento` la mira sobre la cache. Tras desprender a X en la sesion la cache
        ' tiene el bit ABAJO, asi que aquella salia `Return True` sin tocar `resol` y de aca se devolvia el
        ' parse fresco CON EL BUCKET VACIO: Edit Face sembraba de ahi con `Has*=True` y volvia el borrado
        ' de la cara, un gesto mas tarde. La cache es la que la app DIBUJA y la que la puerta MUTA; es la
        ' unica que puede contestar. `propio` queda como respaldo para cuando la cache no tiene nada.
        ' ⛔⛔ SI EL ESTADO YA TIENE LA BASE, ES ESA. Re-calcularla aca vuelve a caminar la cadena, y
        ' un segundo caminante puede elegir otra hoja de una lista nivelada que la que el estado mostro:
        ' saldria la cara de un NPC sobre el cuerpo de otro. Una resolucion, una base.
        '
        ' ⛔⛔⛔ PERO SOLO SI LA BASE NO ESTA VENCIDA, Y ESO SE PREGUNTA POR IDENTIDAD. `RecordBase` es un CACHE:
        ' describe el record que la sesion tenia CUANDO SE DIBUJO. El readback del Save reemplaza la instancia del
        ' parse (`_ctx.NpcCache(fid) = freshNpc`), asi que desde ese momento la base del estado describe un record
        ' que ya no existe. Con la rama incondicional, el usuario editaba tints, guardaba, reabria Edit Face y veia
        ' las capas de ANTES: el seed sale de aca y el overlay ya habia soltado el canal (`StripEspFieldsFromOverlay`).
        ' ⛔ Y NO ALCANZA CON RE-RENDERIZAR DESPUES DE GUARDAR --que ademas se hace--: `PublicarEstadoMostrado` corre
        ' al FINAL de `RenderCurrentStateAsync`, y ese camino tiene salidas tempranas (sin `CurrentBaseState`, pedido
        ' de version vieja, plan sin mallas => "No meshes found"). Con cualquiera de ellas el estado se queda con la
        ' base vieja y el defecto volvia para ESE NPC. La fecha de la base cierra los caminos que REEMPLAZAN la
        ' instancia del parse --el readback del Save, el Reset, cualquier invalidacion-- SIN depender de que el
        ' render llegue a publicar: si las instancias de las que se armo no son las que la sesion tiene hoy, se
        ' recalcula abajo. Lo que NO cierra, y esta dicho en el campo, es la MUTACION EN SITIO (el NPC Editor le
        ' escribe encima a la instancia cacheada: misma referencia, otro contenido) ni un overlay del TERMINAL
        ' editado sin guardar. Esos dos siguen apoyados en el re-render que su propio camino dispara.
        ' ⛔ La comparacion es por REFERENCIA y no por contenido: lo que un re-parse cambia es la INSTANCIA, y dos
        ' parses del mismo record son iguales campo a campo y aun asi uno esta vencido.
        ' ⛔ Y no se pierde "una resolucion, una base": la rama de abajo resuelve con el MISMO ancla de hoja
        ' (`ResolverParaDesprendimiento` -> `HojaDeListaPara` -> `ResolveLvlnPick_Friend`, que lee la hoja MOSTRADA)
        ' y con `SombraDelTerminal`, igual que `BaseDeDibujo`. Lo unico que se pierde es el atajo.
        ' ⛔⛔ SIN FECHA NO SE USA, y la guarda lo dice explicitamente: `Object.ReferenceEquals(Nothing, Nothing)`
        ' es TRUE, asi que sin el `IsNot Nothing` un estado sin fecha (el del horneado, el de la piel en vivo) mas
        ' un NPC que ya no esta en la cache -- un record nuevo borrado en la sesion, donde `GetParsedNpc` devuelve
        ' Nothing -- daban "fresca" con dos nadas y se servia la base vieja, que es justo lo que esto evita.
        Dim baseDelRender = If(_renderHost Is Nothing, Nothing, _renderHost.LastRenderedState)
        If baseDelRender IsNot Nothing AndAlso baseDelRender.RootNpcFormID = rootFid AndAlso
           baseDelRender.RecordBase IsNot Nothing AndAlso
           baseDelRender.BaseArmadaDesde IsNot Nothing AndAlso
           Object.ReferenceEquals(baseDelRender.BaseArmadaDesde, _ctx.GetParsedNpc(rootFid)) AndAlso
           FechaDelTerminalVigente(baseDelRender) Then
            ' ⛔ COPIA: la base del estado es compartida y de solo lectura. El que siembra un editor o
            ' filtra un preset le escribe encima.
            Return baseDelRender.RecordBase.Copia()
        End If

        ' ⛔⛔ UNA SOLA COPIA, ARRIBA, Y TODAS LAS SALIDAS DEVUELVEN ESA. `GetParsedNpc` puede devolver la
        ' instancia VIVA de `_ctx.NpcCache` --la que la app DIBUJA y la que el NPC Editor MUTA--, asi que
        ' entregarla es prestarle a un llamador de solo lectura el objeto del que depende el render. La rama de
        ' arriba ya copia ("la base del estado es compartida y de solo lectura. El que siembra un editor o filtra
        ' un preset le escribe encima"); esta no lo hacia en tres de sus cuatro salidas. Hoy ninguno de los seis
        ' llamadores --ni los dos arneses-- le escribe: esto no arregla un sintoma, saca la posibilidad.
        ' ⛔ COPIAR UNA VEZ Y NO EN CADA `Return`: con un `Copia()` por salida, la decision vive en cuatro
        ' renglones y basta agregar una salida nueva para que uno entregue la instancia viva otra vez. Es lo que
        ' acababa de pasar: el `Return` del record ausente se quedo sin copiar.
        ' ⛔⛔ Y LA PROMESA ES SOLO SOBRE EL RECORD. `NPC_Data.Copia` CLONA el arbol del record pero COMPARTE por
        ' referencia el estado de sesion --`SseTintTexOverride`, `SseSculptHead`, `SseSculptParts`,
        ' `SseCustomMorphs`-- y lo dice su propio doc (`RecordParsers.vb:125-135`, "El estado de sesion se
        ' comparte: no se edita aca"). O sea que esto protege el arbol del record, NO esos cuatro campos: quien
        ' vaya a escribirlos tiene que clonarlos el.
        Dim vivo = If(_ctx.GetParsedNpc(rootFid), propio)
        ' ⛔ TAMBIEN ESTA SALIDA COPIA. `Copia()` maneja el record ausente (`RecordParsers.vb`: si `Record` es
        ' Nothing, la copia lo deja en Nothing), asi que copiar aca es gratis -- y dejarla sin copiar era
        ' exactamente la salida que el comentario de arriba dice venir a matar.
        If vivo Is Nothing Then Return Nothing
        If vivo.Record Is Nothing Then Return vivo.Copia()
        Dim npc = vivo.Copia()
        If Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags,
                                                  NPC_TemplateCategory.Traits) Then Return npc

        Dim resol As NpcTemplateMaterializer.TraitsResolution = Nothing
        Dim guardarResol As Boolean = False
        Dim motivo As String = Nothing
        If Not ResolverParaDesprendimiento(rootFid, NPC_TemplateCategory.Traits,
                                           resol, guardarResol, motivo) Then Return npc
        If resol.Source Is Nothing Then Return npc

        ' ⛔⛔ `soloCopiar:=True` -- ES LA MISMA LEY QUE LA RAMA DE ARRIBA, y aca faltaba. Esa rama arma la base
        ' con `NpcRecordOverlay.BaseDeDibujo`, que copia el bucket Traits en modo `soloCopiar` porque CONSULTAR NO
        ' DESPRENDE. Sin el flag, la MISMA pregunta contestaba distinto segun si el NPC era el de la pantalla: por
        ' esta rama la copia salia con el bit 0 de Traits BAJADO y ademas se disparaba `[TPLT-MATERIALIZE]` --el log
        ' del desprendimiento-- en una consulta de solo lectura. MEDIDO que hoy lo unico observable era esa linea
        ' de log: ninguno de los seis llamadores, ni los dos arneses que la llaman (`EstadoAbGate`,
        ' `HerenciaAlDibujarGate`), lee `ConfigurationTemplateFlags` del record devuelto. La divergencia entre las
        ' dos ramas no era observable, y es la que se cierra.
        ' ⛔ Se materializa SOBRE `npc`, que ya ES la copia de arriba: no hay una segunda.
        NpcTemplateMaterializer.MakeCategoryOwn(npc, NPC_TemplateCategory.Traits, resol, soloCopiar:=True)
        Return npc
    End Function

    ''' <summary>⛔⛔ LA OTRA MITAD DE LA FECHA DE LA BASE: si el TERMINAL del que se copio el bucket de Traits
    ''' sigue siendo la instancia que la sesion tiene hoy.
    ''' <para>Hace falta porque la base de un heredero se deriva de DOS records --el propio y el terminal
    ''' (`BaseDeDibujo(npc, SombraDelTerminal(terminal))`)-- y comparando solo el propio el defecto sobrevivia por
    ''' la plantilla: se edita y se guarda la PLANTILLA, el readback reemplaza SU instancia, el heredero que esta
    ''' en pantalla no esta entre los guardados --asi que no se re-renderiza-- y su fecha propia seguia
    ''' coincidiendo ⇒ se servia la base armada con la plantilla PRE-Save y Edit Face sembraba los tints viejos.
    ''' Es el mismo defecto que reporto el usuario, por la otra punta.</para>
    ''' <para>Un NPC que no hereda no tiene terminal sellado y no hay nada que comparar: para el, la fuente de
    ''' Traits es el mismo root (`NpcStateFactory.CreateOwnTraitsState`) o cero.</para></summary>
    Private Function FechaDelTerminalVigente(st As NPCVisualState) As Boolean
        If st.BaseArmadaDesdeTerminal Is Nothing Then
            ' Sin terminal sellado, la base no saco nada de ningun terminal. Se exige que el estado tampoco
            ' declare uno AJENO: si declara una fuente de Traits distinta del root, la base SI se armo con ella y
            ' la fecha falta.
            ' ⛔⛔ HUECO DECLARADO: la cadena que NO RESOLVIO no deja rastro en el estado. `ResolveTraitsStateFromNPC`
            ' cae a `CreateOwnTraitsState(npc, pm)` cuando `FuenteDelRender` devuelve Nothing, y eso pone
            ' `SourceFormID = npc.FormID` -- o sea que un heredero cuya plantilla falta es INDISTINGUIBLE de un NPC
            ' que no hereda. Consecuencia: si esa plantilla aparece a mitad de sesion (otro orden de carga, un
            ' plugin que se monta), esta funcion sigue diciendo "vigente" y se sirve la base armada SIN plantilla.
            ' ⛔ Aca hubo una linea que decia cubrirlo --`Return GetParsedNpc(TraitsSourceFormID) Is Nothing`-- y era
            ' INALCANZABLE por lo de arriba: la condicion anterior ya devolvia True. Se saco. Cubrirlo de verdad
            ' pide sellar en el estado el FormID de la plantilla que no resolvio, y eso es `TraitsState`: otro alcance.
            Return st.TraitsSourceFormID = 0UI OrElse st.TraitsSourceFormID = st.RootNpcFormID
        End If
        Return Object.ReferenceEquals(st.BaseArmadaDesdeTerminal, _ctx.GetParsedNpc(st.TraitsSourceFormID))
    End Function

    ''' <summary>⛔⛔ EL MISMO AVISO DE LA PUERTA, para el desprendimiento que NO pasa por el overlay.
    ''' <para>El NPC Editor baja el bit cuando el usuario cambia Race, Voice, OBTS o APPR — no hace falta que
    ''' destilde `Use Traits`. Eso es desprendimiento IMPLICITO, la clase exacta para la que se decidio H-1.10,
    ''' y hasta ahora pasaba MUDO: se cambiaba una voz y el NPC dejaba de heredar la cara para siempre.</para>
    ''' <para>⛔ Destildar `Use-X` a mano NO pasa por aca y esta bien: ese gesto es EXPLICITO y ya tiene su
    ''' preflight y su cartel. El aviso es para lo implicito.</para>
    ''' <para>⛔ Reusa el diálogo, el «no volver a avisar» de la sesion y la costura de arnes de la puerta:
    ''' no nace un segundo dueño del aviso, nace un segundo LLAMADOR.</para></summary>
    ''' <returns>True si se puede seguir. False = el usuario dijo que no.</returns>
    Friend Function ConfirmarDesprendimientoDeCategorias(npcFormID As UInteger,
                                                        cats As IEnumerable(Of NPC_TemplateCategory)) As Boolean
        If cats Is Nothing Then Return True
        Dim npc = _ctx.GetParsedNpc(npcFormID)
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return True
        ' Solo avisa si de verdad hay algo que desprender: una categoria que el NPC ya posee no cambia nada.
        Dim hayHerencia = cats.Any(Function(c) NpcTemplateHelpers.HasTemplateFlag(
                                       npc.Record.ConfigurationTemplateFlags, c))
        If Not hayHerencia Then Return True
        If _noAvisarDesprendimiento Then Return True

        Dim etiqueta = NpcLabelParaAviso(npc, npcFormID)
#If DEBUG Then
        If ConfirmarDesprendimientoParaArnes IsNot Nothing Then Return ConfirmarDesprendimientoParaArnes(etiqueta)
#End If
        Using dlg As New DetachWarningDialog(etiqueta)
            Dim siguio = (dlg.ShowDialog(Me) = DialogResult.Yes)
            If siguio AndAlso dlg.NoVolverAAvisar Then _noAvisarDesprendimiento = True
            Return siguio
        End Using
    End Function

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes: EL TONO DEL CUERPO tal como lo resuelve el render.
    ''' <para>⛔ ACA HABIA TRES `summary` APILADOS sobre esta unica funcion --uno de `SombraDelTerminal`,
    ''' otro de `TintesDeLaCaraParaArnes` y este--, con lo cual esas dos quedaron SIN doc y esta quedo
    ''' con dos descripciones ajenas encima. Lo cazó el revisor. Pegar un `summary` arriba del anterior
    ''' no lo reemplaza: los apila, y el compilador no dice nada.</para>
    ''' <para>⛔ Y el texto que traia era el de la ley de hace tres vueltas --«toma el color GUARDADO
    ''' de su plantilla, no una derivacion»-- que es lo contrario de lo que el codigo hace hoy: el
    ''' heredero DERIVA del tinte de su plantilla.</para></summary>
    Friend Function TonoDelCuerpoParaArnes(state As NPCVisualState) As Color?
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.TonoDelCuerpoParaArnes")
        Return _materialResolver.ResolveNpcBodySkinToneColor(state)
    End Function

    ''' <summary>⛔ Costura de arnes (EstadoAbGate --qnam-preview, gd-12 §10.4): LA guarda del soft-light del cuerpo que lee el
    ''' render (NpcFaceTintResolver.AplicaSoftLightDelCuerpo), no una copia.</summary>
    Friend Function AplicaSoftLightDelCuerpoParaArnes(state As NPCVisualState) As Boolean
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.AplicaSoftLightDelCuerpoParaArnes")
        Return _faceTintResolver.AplicaSoftLightDelCuerpo(state)
    End Function

    ''' <summary>⛔ Costura de arnes (EstadoAbGate --qnam-preview [qnam-preview-skee]): el tono de los centinelas skee −2 de la
    ''' vista previa, la misma funcion que usa el pliegue (NpcFaceTintResolver.TonoDeSkeeDeLaVistaPrevia).</summary>
    Friend Function TonoDeSkeeParaArnes(state As NPCVisualState) As Double()
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.TonoDeSkeeParaArnes")
        Return _faceTintResolver.TonoDeSkeeDeLaVistaPrevia(state)
    End Function
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes: el compositor de tintes DEL RENDER, entrando por su llamador.
    ''' <para>Existe porque el caso que mide la cara del heredero le pasaba el modelo A MANO, asi que
    ''' media el interior de `FaceTintLayerBuilder` y no la ELECCION del modelo -- que fue el defecto
    ''' cabecera de esta ola (`state.FormID` en vez de `FaceAppearanceSourceFormID`).</para></summary>
    Friend Function TintesDeLaCaraParaArnes(state As NPCVisualState) As NPC_Data
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.TintesDeLaCaraParaArnes")
        Return _faceTintResolver.BuildFaceTintLayerInputs(state).npcData
    End Function
#End If

    Friend Function SombraDelTerminal(terminal As NPC_Data) As NPC_Data
        Return NpcRecordOverlay.SombraDelTerminal(terminal, _appliedPresets, _pluginManager,
                                                  AddressOf ResolveLmSkinTemplate,
                                                  AddressOf _ctx.ParseRaceCanonCached,
                                                  _resHeadParts)
    End Function

    ''' <summary>⛔ Envoltorio. Ver `NpcRecordOverlay.BaseDeDibujo`.</summary>
    Friend Function BaseDeDibujo(root As NPC_Data, sombraDelTerminal As NPC_Data) As NPC_Data
        Return NpcRecordOverlay.BaseDeDibujo(root, sombraDelTerminal)
    End Function

    ''' <summary>Store (or replace) the NPC's authored record override. An empty override is dropped so it never
    ''' reaches the save apply. Called by the NPC Editor on OK.</summary>
    Friend Sub SetNpcRecordOverride(npcFormID As UInteger, ov As NpcRecordOverride)
        If ov Is Nothing OrElse ov.IsEmpty Then
            _npcRecordOverrides.Remove(npcFormID)
        Else
            _npcRecordOverrides(npcFormID) = ov
        End If
    End Sub

    ''' <summary>Seed the NPC Editor's Inventory-tab outfit fields with the EFFECTIVE Default/Sleep outfit
    ''' FormIDs — the LooksMenu overlay override when one is set (e.g. a prior Edit Outfit pick), else the raw
    ''' record value the caller passes in. Outfit edits live in the same overlay as the Edit Outfit picker, so
    ''' the editor must show the overlaid value, not the stale raw DOFT/SOFT. Out params default to the raws.</summary>
    ''' <para>⛔ `baseDefault`/`baseSleep` son los atuendos del BUCKET Inventory ya resuelto --el terminal de la
    ''' cadena--, no los del record crudo: para un heredero el atuendo propio es letra muerta que el motor pisa.</para>
    Friend Sub GetEffectiveNpcOutfitsForEditor(npcFormID As UInteger, baseDefault As UInteger, baseSleep As UInteger,
                                               ByRef effectiveDefault As UInteger, ByRef effectiveSleep As UInteger)
        effectiveDefault = baseDefault
        effectiveSleep = baseSleep
        Dim p = NpcRecordOverlay.OverlayDeAutoria(npcFormID, _appliedPresets)
        If p IsNot Nothing Then
            If p.DefaultOutfitFormIDOverride.HasValue Then effectiveDefault = p.DefaultOutfitFormIDOverride.Value
            If p.SleepOutfitFormIDOverride.HasValue Then effectiveSleep = p.SleepOutfitFormIDOverride.Value
        End If
    End Sub

    ''' <summary>Commit a Default (DOFT) outfit override from the NPC Editor onto the LooksMenu overlay — the SAME
    ''' path the Edit Outfit picker uses, so the preview, outfit combo and Save all resolve it once.
    ''' <paramref name="value"/>: Nothing = clear the override (preserve raw NPC.DOFT); 0 = no outfit; other =
    ''' OTFT FormID. Creates the overlay preset on demand when setting a value; clearing with no preset is a
    ''' no-op. Only call when the field actually changed, so an untouched outfit never clobbers a prior pick.</summary>
    Friend Sub SetNpcDefaultOutfitOverrideFromEditor(npcFormID As UInteger, value As UInteger?)
        Dim p = EnsureOverlayPresetForOutfit(npcFormID, value)
        If p IsNot Nothing Then p.DefaultOutfitFormIDOverride = value
    End Sub

    ''' <summary>Commit a Sleep (SOFT) outfit override from the NPC Editor onto the LooksMenu overlay. Same shape
    ''' and semantics as <see cref="SetNpcDefaultOutfitOverrideFromEditor"/> but for NPC.SOFT.</summary>
    Friend Sub SetNpcSleepOutfitOverrideFromEditor(npcFormID As UInteger, value As UInteger?)
        Dim p = EnsureOverlayPresetForOutfit(npcFormID, value)
        If p IsNot Nothing Then p.SleepOutfitFormIDOverride = value
    End Sub

    ''' <summary>Return the overlay preset for this NPC, creating one when we're about to STORE an override value
    ''' (HasValue). When clearing (value = Nothing) and no preset exists, return Nothing — there's nothing to
    ''' clear, and we must not conjure an empty overlay that would spuriously flag the NPC as changed.</summary>
    Private Function EnsureOverlayPresetForOutfit(npcFormID As UInteger, value As UInteger?) As LooksmenuLoader.LooksmenuPreset
        Dim p = NpcRecordOverlay.OverlayDeAutoria(npcFormID, _appliedPresets)
        If p IsNot Nothing Then Return p
        If Not value.HasValue Then Return Nothing
        p = New LooksmenuLoader.LooksmenuPreset()
        _appliedPresets(npcFormID) = p
        Return p
    End Function

    ''' <summary>Enhebra el estado de la app en <see cref="NpcRecordOverrideApplier.MaterializarCategorias"/>.
    ''' Es el delegado <see cref="NpcOverrideSaver.SaveContext.MaterializarCategorias"/>, y por eso lleva
    ''' <c>strict</c> hasta el fondo en vez de fijarlo: con <c>strict:=True</c> (el guardado) una categoría que no
    ''' se puede materializar ABORTA — si el bit Use-X se bajara igual, la plantilla dejaría de llenar el campo y
    ''' el NPC se quedaría con su valor propio vacío. Con <c>strict:=False</c> (el diálogo, que compone lo mismo
    ''' sólo para LEER un bit) devuelve el motivo en vez de matar el proceso al abrirse.
    ''' <para>⛔ Ya no enhebra ni el resolvedor de la cadena ni el de LVLN: la cadena se resolvió UNA vez, en el
    ''' NPC Editor, y viaja congelada en <c>NpcRecordOverride.MaterializedSources</c>. Tampoco enhebra
    ''' «¿este NPC tiene overlay?»: el overlay ahora se estampa DESPUÉS y gana por llegar último.</para>
    ''' <para>El cuerpo vive en <see cref="NpcRecordOverrideApplier"/> para que un arnés pueda medir la
    ''' PRECEDENCIA overlay-vs-override sin replicarla: media ley del guardado era inalcanzable desde
    ''' <c>Tools/</c> mientras vivía en un <c>Private</c> de este formulario. Wrapper fino, el mismo patrón que
    ''' <see cref="ApplyPresetOverlayToNpcData"/> sobre <see cref="NpcRecordOverlay"/>.</para></summary>
    Private Function MaterializarCategoriasDelEditor(npcSpec As NPC_Data, npcFormID As UInteger, strict As Boolean) As String
        Return NpcRecordOverrideApplier.MaterializarCategorias(npcSpec, npcFormID, _npcRecordOverrides, strict)
    End Function

    ''' <summary>La otra mitad: los escalares y las listas del NPC Editor. Delegado
    ''' <see cref="NpcOverrideSaver.SaveContext.AplicarEscalares"/>, y corre DESPUÉS del overlay.</summary>
    Private Sub AplicarEscalaresDelEditor(npcSpec As NPC_Data, npcFormID As UInteger)
        NpcRecordOverrideApplier.AplicarEscalares(npcSpec, npcFormID, _npcRecordOverrides)
    End Sub


    ''' <summary>In-memory clipboard for Copy Look / Paste Look. Lives at process scope so the
    ''' user can copy from one NPC and paste onto another (which is the whole point of testing
    ''' the overlay path round-trip with no JSON file involved).</summary>
    Private _clipboardPreset As LooksmenuLoader.LooksmenuPreset = Nothing

    ''' <summary>Source race FormID of the NPC the clipboard was copied from. Stored separately
    ''' from <see cref="_clipboardPreset"/> because the LooksMenu schema doesn't carry race
    ''' (CharGenInterface.cpp:90 only writes Gender). Used by <see cref="IsClipboardCompatibleWithCurrentNpc"/>
    ''' to gate Paste so the user can only paste between NPCs of the same race + gender — outside
    ''' that boundary the HDPTs (gender-specific) and morph hashes (race-specific) don't translate
    ''' and the result is visually broken.</summary>
    Private _clipboardSourceRaceFormID As UInteger = 0UI

    ''' <summary>Currently-selected NPC matches the clipboard's source NPC by race AND gender.
    ''' Returns False when there's no clipboard yet, no NPC selected, or either dimension differs.</summary>
    Private Function IsClipboardCompatibleWithCurrentNpc() As Boolean
        If _clipboardPreset Is Nothing Then Return False
        If _renderHost.CurrentBaseState Is Nothing Then Return False
        If _renderHost.CurrentBaseState.RaceFormID <> _clipboardSourceRaceFormID Then Return False
        Dim targetGender As Byte = If(_renderHost.CurrentBaseState.IsFemale, CByte(1), CByte(0))
        If _clipboardPreset.Gender <> targetGender Then Return False
        Return True
    End Function

    ''' <summary>Re-evaluate the Paste button's enable state. Call after Copy completes (clipboard
    ''' just changed) and after every NPC selection change (target just changed). Marshals to UI
    ''' thread when needed.</summary>
    Private Sub UpdatePasteLookEnabled()
        Dim shouldEnable = IsClipboardCompatibleWithCurrentNpc()
        If InvokeRequired Then
            Invoke(Sub() ButtonPasteLook.Enabled = shouldEnable)
        Else
            ButtonPasteLook.Enabled = shouldEnable
        End If
    End Sub

    ''' <summary>LooksmenuPreset con lo que se está renderizando: lee el mismo NPC_Data efectivo que
    ''' consume el render y emite el esquema Save de LooksMenu, para que Paste use exactamente el
    ''' camino ApplyPresetOverlayToNpcData de Load (sin codepath paralelo ni drift de esquema).
    ''' Fidelidad a CharGenInterface.cpp SavePreset: HeadParts descarta IsExtraPart (0x08) — los
    ''' extras vuelven solos porque CollectHeadPartCandidate expande el HNAM en render; Tints saltea
    ''' Value=0. Divergencia deliberada: Morphs.Intensity se escribe aunque sea 1.0, porque es lo que
    ''' LoadPreset interpreta.</summary>
    Private Function BuildPresetFromState(state As NPCVisualState) As LooksmenuLoader.LooksmenuPreset
        If state Is Nothing Then Return Nothing
        Dim modelFormID = NpcStateFactory.FaceAppearanceSourceFormID(state)
        Dim raw = _ctx.GetParsedNpc(modelFormID)
        If raw Is Nothing Then Return Nothing
        ' Capture rendered state — overlay-on-top-of-template, just like the renderer reads it.
        ' ⛔ Y "just like the renderer" es el overlay de DIBUJO: con la autoria pelada, Copy Look sobre un
        ' heredero copiaba la autoria VACIA de X en vez de la cara que estaba en pantalla.
        Dim effective = AplicarOverlayDeDibujo(state)

        Dim preset As New LooksmenuLoader.LooksmenuPreset With {
            .SourcePath = $"<clipboard from {raw.EditorID}>",
            .Gender = If(state.IsFemale, CByte(1), CByte(0))
        }

        ' HeadParts. state.HeadPartFormIDs only carries explicit NPC.PNAM entries — slots that
        ' the NPC didn't override (Meatcaps for most humans, Teeth/HeadRear sometimes) get filled
        ' by the race at render time, NOT before. LooksMenu's SavePreset (CharGenInterface.cpp:79-103)
        ' and skee64's (PresetInterface.cpp:343-366) read npc->headParts, the runtime list, so the preset
        ' takes THE list of the one seat (HeadPartResolver.PresetHeadParts: Skyrim SE the InitItem's list
        ' in its order with `type` = the position, P-S5-8; Fallout 4 the roots by type, as before) without
        ' the IsExtraPart (flag 0x08) entries — addons (lashes, hairlines, AO meshes) the engine regenerates
        ' from each main HDPT's HNAM extras. ⛔ Por la SEDE, sin guarda previa: un head part BORRADOR resuelve.
        For Each hp In HeadPartResolver.PresetHeadParts(state.RaceFormID, state.IsFemale, state.HeadPartFormIDs,
                                                        _ctx.SedeDeHeadParts(), AddressOf _ctx.ParseRaceCanonCached)
            preset.HeadPartFormIDs.Add(hp.FormID)
            If hp.Position >= 0 Then preset.HeadPartPositions(hp.FormID) = hp.Position
        Next

        preset.HairColorFormID = state.HairColorFormID
        preset.WeightThin = state.WeightThin
        preset.WeightMuscular = state.WeightMuscular
        preset.WeightFat = state.WeightFat

        ' Morphs (chargen face vertex via MSDK/MSDV, body region via MRSV, face bones via FMRI/FMRS,
        ' intensity via FMIN). All come from the effective record so overlay values win.
        For Each kv In effective.Record.MorfosDeCara()
            preset.ChargenFaceMorphs(kv.Key) = kv.Value
        Next
        preset.BodyMorphValues.AddRange(effective.Record.ValoresDeRegionCorporal())
        Dim effectiveFo4 = TryCast(effective.Record, Canon.NpcFO4)
        If effectiveFo4 IsNot Nothing Then
            For Each fm In effectiveFo4.FaceMorphs
                preset.FaceBoneRegions(fm.FaceMorphIndex) = New Single() {
                    fm.ValuesPositionX, fm.ValuesPositionY, fm.ValuesPositionZ,
                    fm.ValuesRotationX, fm.ValuesRotationY, fm.ValuesRotationZ, fm.ValuesScale}
            Next
        End If
        preset.FacialMorphIntensity = effective.Record.IntensidadDeMorfoFacial()

        ' BodySlide vertex sliders: F4SE-only, no record-level source. Pulled directly from the
        ' overlay preset for this NPC because ApplyPresetOverlayToNpcData doesn't touch them
        ' (NPC_Data has no BodyMorphs field). Without this copy Save LooksMenu would drop every
        ' BodySlide slider the user dialed in via the Edit Body form.
        Dim overlay = NpcRecordOverlay.OverlayDeAutoria(state.RootNpcFormID, _appliedPresets)
        If overlay IsNot Nothing Then
            For Each kv In overlay.BodyMorphSliders
                preset.BodyMorphSliders(kv.Key) = kv.Value
            Next
            ' Body overlays (tattoos / body paint): F4SE-only, no record-level source, same as
            ' BodyMorphSliders above. Deep-clone each entry (cloning the float arrays so the
            ' snapshot is independent) so Copy Look captures them and Save Looksmenu emits them.
            For Each ov In overlay.Overlays
                preset.Overlays.Add(New LooksmenuLoader.OverlayEntry With {
                    .TemplateId = ov.TemplateId,
                    .Priority = ov.Priority,
                    .Tint = CType(ov.Tint?.Clone(), Single()),
                    .OffsetUV = CType(ov.OffsetUV?.Clone(), Single()),
                    .ScaleUV = CType(ov.ScaleUV?.Clone(), Single())
                })
            Next
            ' LM SkinTemplate id is overlay-only (no record source). Carry through so Copy Look
            ' captures it and Save Looksmenu emits it.
            preset.SkinTemplateId = If(overlay.SkinTemplateId, "")
            ' Ajuste manual del tono del cuerpo (QNAM): overlay-only igual que los de arriba, y PARTE DEL LOOK
            ' -es la correccion que hace que ese cuerpo y esa cara se lean como la misma piel-, asi que viaja
            ' con Copy Look. Se filtra junto con los TINTS (PresetCategoryFilter, categoria FaceTints): es un
            ' ajuste de tinte, no una categoria nueva.
            preset.SkinToneOffset = SkinToneQnamOffset.CloneOrNothing(overlay.SkinToneOffset)
        End If

        ' NPC.WNAM skin override: capturamos la skin EFECTIVA que se está renderizando ahora —
        ' que ya considera overlay.SkinFormIDOverride si existe, raw NPC.WNAM como fallback, y
        ' RACE.WNAM si ambos son 0 (ver ApplyRaceFallbacks / RecomputeEffectiveSkinFormID).
        ' Capturar state.SkinFormID directamente vs overlay-only garantiza que Copy → Paste
        ' transfiera el skin AUNQUE el NPC source no tenga overlay explícito (caso típico:
        ' vanilla NPC con WNAM autoreado).
        ' SerializePreset SÍ emite este campo (`_npcm_SkinFormID`, LooksmenuLoader.vb). Consecuencia REAL,
        ' deliberada y compartida con DOFT/SOFT: como se captura la piel EFECTIVA (incluye el fallback
        ' RACE.WNAM), todo preset guardado PINNEA esa ARMO, y cargarlo sobre un NPC de otra raza se la
        ' impone. Es la misma ley que los dos campos de abajo; si algún día se quiere cambiar, se cambian
        ' los TRES juntos.
        preset.SkinFormIDOverride = state.SkinFormID

        ' NPC.DOFT default outfit: capturamos el outfit EFECTIVO (post-override) igual que skin.
        ' Se arrastra Copy → Paste (gated por options.Outfit) y SerializePreset lo emite como
        ' _npcm_DefaultOutfit. state.DefaultOutfitFormID ya considera el override aplicado en
        ' ResolveNPCBaseState.
        preset.DefaultOutfitFormIDOverride = state.DefaultOutfitFormID
        ' NPC.SOFT sleep outfit: MISMO par que DOFT — la categoría Outfit del filtro de Paste revierte
        ' LOS DOS (ver PresetCategoryFilter), así que los dos tienen que capturarse acá simétricamente:
        ' si sólo viajara el DOFT, con Outfit tildado el sleep outfit del NPC origen nunca llegaría al
        ' destino (quedaría en Nothing = "preservar el del destino").
        preset.SleepOutfitFormIDOverride = state.SleepOutfitFormID

        ' NPC_.FTST (face TXST), rama FO4. La de SSE vive más abajo, en el bloque de Skyrim, y lee
        ' `state.ExplicitHeadTextureFormID`; acá NO se puede leer ese campo: en FO4 el render lo pisa con el face
        ' TXST de la plantilla de piel de LooksMenu (NpcStateResolver, bloque de la plantilla), y copiarlo lo
        ' convertiría en un FTST fijo — si al pegar se destilda la categoría de la plantilla, el destino se quedaría
        ' igual con la cara de la plantilla. La plantilla ya viaja en su propio carrier (`SkinTemplateId`, arriba).
        ' Por eso: el OVERLAY si declara (distingue "sin override" de "clear", que el record no puede), si no el
        ' FTST PROPIO del record que se está dibujando (`raw` = la fuente de apariencia, heredero incluido).
        ' Tri-estado igual que SSE: FTST=0 ⇒ Nothing (preservar el del destino), nunca Some(0) = CLEAR.
        If Config_App.Current Is Nothing OrElse Config_App.Current.Game <> Config_App.Game_Enum.Skyrim Then
            If overlay IsNot Nothing AndAlso overlay.HeadTextureFormIDOverride.HasValue Then
                preset.HeadTextureFormIDOverride = overlay.HeadTextureFormIDOverride
            ElseIf raw.Record.HeadTexture <> 0UI Then
                ' If/Then y no el ternario: con un nullable el ternario convierte el Nothing en 0 = CLEAR.
                preset.HeadTextureFormIDOverride = raw.Record.HeadTexture
            Else
                preset.HeadTextureFormIDOverride = Nothing
            End If
        End If

        ' NPC.ACBS bit 0x04 "Is CharGen Face Preset": se captura el valor EFECTIVO (overlay si existe,
        ' si no el bit crudo); sin esto Copy->Paste perdía la flag aunque el checkbox estuviera activo.

        If overlay IsNot Nothing AndAlso overlay.IsCharGenFacePreset.HasValue Then
            preset.IsCharGenFacePreset = overlay.IsCharGenFacePreset.Value
        Else
            preset.IsCharGenFacePreset = raw.Record.ConfigurationFlagsIsCharGenFacePreset
        End If

        ' WYSIWYG: with the SkinTemplateId carried over, materialize the template's HDPT bundle
        ' into preset.HeadPartFormIDs so a paste at the destination NPC still emits the correct
        ' PNAM at Save ESP time. Without this, the clipboard would carry SkinTemplateId but its
        ' headRear swap would only ever exist in the runtime shadow, dropping out of any ESP
        ' the destination NPC writes after a paste.
        ' ⛔ RONDA 14 (rev-35, DECISIONES 15b): esto es el snapshot del ORIGEN (lo que tambien guarda Save LooksMenu), con
        ' el sexo del origen. Al PEGAR, el bundle y los tintes se re-resuelven con el sexo efectivo del DESTINO en
        ' `ArmarPresetDePegado` (retira lo inyectado aca para otro sexo y materializa el del destino).
        NpcRecordOverlay.MaterializeLmTemplateBundleToPreset(preset, state.IsFemale, AddressOf ResolveLmSkinTemplate,
                                                     state.RecordBase)

        ' Tints: se saltean las entradas Value=0. El ORDEN importa, porque determina el orden de composicion de
        ' capas en render. El orden natural del record es el del ESP (TETI/TEND), pero el motor in-game reordena
        ' los tints al de las Options de los TintTemplateGroups de la RACE, y eso es lo que hace que un blend no
        ' conmutativo como SoftLight de un resultado estable entre Save y Load de LooksMenu. Como LM in-game
        ' escribe en orden de grupo de RACE, para round-trippear hay que igualarlo.
        ' Ademas se resuelve el TemplateColorIndex posicional de cada capa (el TEND vanilla guarda la POSICION en
        ' el array TTEC de la RACE) al TemplateIndex absoluto de ese color, que es lo que emite LooksMenu: sin
        ' esa conversion el ColorID round-trippea como 0, que es la posicion que suele usar vanilla.
        Dim raceRec = If(state.RaceFormID <> 0UI, _pluginManager.GetRecord(state.RaceFormID), Nothing)
        Dim race As Canon.IRace = Nothing
        If raceRec IsNot Nothing AndAlso raceRec.Header.Signature = "RACE" Then
            race = _ctx.ParseRaceCanonCached(raceRec)
        End If

        ' Build a TETI.Index → RACE-order rank dict by walking the gender-appropriate TintGroups
        ' Options in order of appearance. Layers whose Index isn't found in the RACE (custom mods?)
        ' get rank Integer.MaxValue → appended at the end.
        Dim raceTintRank As New Dictionary(Of UShort, Integer)
        If race IsNot Nothing Then
            Dim tintGroups = LmCustomTintLoader.Fusionar(race, state.IsFemale, _pluginManager, _ctx.DataPath)
            Dim rank As Integer = 0
            For Each grp In tintGroups
                For Each opt In grp.Options
                    If Not raceTintRank.ContainsKey(opt.Index) Then
                        raceTintRank(opt.Index) = rank
                        rank += 1
                    End If
                Next
            Next
        End If

        Dim layersWithRank = LooksmenuLoader.CapasDeTinteDelRecord(effective.Record).
            Where(Function(tl) tl.Value > 0).
            Select(Function(tl, originalIdx)
                       Dim r As Integer = Integer.MaxValue
                       raceTintRank.TryGetValue(tl.Index, r)
                       Return New With {.Layer = tl, .Rank = r, originalIdx}
                   End Function).
            OrderBy(Function(x) x.Rank).
            ThenBy(Function(x) x.originalIdx).
            ToList()

        For Each entry In layersWithRank
            Dim cloned = CloneFaceTint(entry.Layer)
            ResolveTemplateColorIdToAbsolute(cloned, race, state.IsFemale)
            preset.FaceTintLayers.Add(cloned)
        Next

        ' SSE (Skyrim) capture. All FO4 capture above is game-agnostic and untouched; this branch ONLY runs
        ' under Skyrim so FO4 Copy/Save snapshots stay byte-identical. It populates the preset's SSE carriers
        ' (weight / body morphs / body overlays / NAM9-NAMA head morphs / sculpt / custom morphs / tints) so
        ' Copy and Save capture the FULL effective SSE state, exactly as the render+bake read it.
        '
        ' Source priority per field: the existing overlay `_appliedPresets(RootNpcFormID)` (fetched as `overlay`
        ' earlier in this function) wins because it holds live edits; record-backed fields fall back to the parsed NPC (`raw`)
        ' when the overlay is absent or hasn't set them. Body morphs / sculpt / custom morphs / body overlays
        ' have NO record source (F4SE/RaceMenu-only) → left empty when there is no overlay.
        If Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then
            ' --- Vanilla body weight (NAM7): overlay SseWeight else record NAM7 (default 100). ---
            If overlay IsNot Nothing AndAlso overlay.SseWeight.HasValue Then
                preset.SseWeight = overlay.SseWeight.Value
            ElseIf raw.Record.TienePesoDeSkyrim() Then
                preset.SseWeight = raw.Record.PesoDeSkyrim()
            Else
                preset.SseWeight = 100.0F
            End If

            ' --- Head morphs (NAM9 18 floats + slot 18 VampireMorph + NAMA 4 type uints): del record EFECTIVO
            ' (post-overlay), el mismo NPC_Data que leen el render y el bake — la misma fuente que los morfos
            ' chargen de FO4 de más arriba (`effective.Record.MorfosDeCara()`).
            ' Antes había una rama que clonaba `overlay.SseNam9`. Ya no sirve: el overlay lleva EXACTAMENTE los
            ' índices que el .jslot cubrió (skee64 ApplyPresetData :188-192 escribe `option[i]` posicional, así
            ' que un archivo de 5 entradas deja [5..17] como estaban en el record) y ese clon podía medir menos
            ' de 18 ⇒ el snapshot perdía la cola propia del NPC. El efectivo ya tiene overlay-sobre-record
            ' resuelto por NpcRecordOverlay, incluido el slot 18.
            Dim effNam9 = effective.Record.DeslizadoresDeCara()
            Dim effNama = effective.Record.PartesDeCara()
            Dim nam9(SseNam9MorphMap.Nam9SliderCount - 1) As Single
            For i = 0 To SseNam9MorphMap.Nam9SliderCount - 1
                If effNam9 IsNot Nothing AndAlso i < effNam9.Length Then
                    Dim v = effNam9(i)
                    If Single.IsNaN(v) OrElse Single.IsInfinity(v) Then v = 0.0F
                    nam9(i) = v
                End If
            Next
            Dim nama(SseNam9MorphMap.NamaFamilyCount - 1) As UInteger
            For f = 0 To SseNam9MorphMap.NamaFamilyCount - 1
                ' El centinela 0xFFFFFFFF ("esta familia NO tiene tipo asignado") viaja INTACTO — NO
                ' colapsarlo a 0, que es un tipo REAL: el lector del .jslot (RaceMenuPresetMapper,
                ' "0xFFFFFFFF = unset/default, preserved (never forced to a real type 0)") y el motor
                ' lo distinguen igual (skee asigna el tipo tal cual, `presets[i] = value`,
                ' PresetInterface.cpp:1052-1058; NpcMorphResolver no hace nada con el centinela y
                ' aplica el morph "Default" con peso 1.0 con el 0). Colapsarlo le CAMBIA LA CARA a un
                ' NPC sin NAMA al guardar y recargar su preset.
                ' Medido: en los 48 presets reales conviven 43 centinelas y 27 ceros, o sea que RaceMenu
                ' escribe los dos y el centinela es un valor legítimo del formato.
                ' El sitio gemelo es PresetCategoryFilter (misma ley, mismo motivo).
                nama(f) = If(effNama IsNot Nothing AndAlso f < effNama.Length,
                             effNama(f), SseNam9MorphMap.NamaUnset)
            Next
            ' Slot 18 del NAM9 (VampireMorph): fuera de los 18 sliders editables, pero parte del record. Se
            ' captura para que ToJslot no lo reemplace por su constante. Ver LooksmenuPreset.SseVampireMorph.
            ' Sale del efectivo, así que ya trae el del .jslot cargado si lo hubo (NpcRecordOverlay escribe
            ' `n9(18)` cuando `SseVampireMorph.HasValue`).
            preset.SseVampireMorph = VampireMorphFromNam9(effective)
            preset.SseNam9 = nam9
            preset.SseNama = nama
            ' `Has` = hay canal que escribir: el overlay lo declaró, o el record lo trae.
            preset.HasSseMorphs = (overlay IsNot Nothing AndAlso overlay.HasSseMorphs) OrElse
                                  effNam9 IsNot Nothing OrElse effNama IsNot Nothing

            ' --- Face tints (TINI/TINC/TINV/TIAS): overlay if set, else the record's authored list. ---
            If overlay IsNot Nothing AndAlso overlay.HasSseTints AndAlso overlay.SseTintLayers IsNot Nothing Then
                preset.SseTintLayers = PresetCategoryFilter.CloneSseTintLayers(overlay.SseTintLayers)
                preset.HasSseTints = True
            Else
                Dim delRecord = LooksmenuLoader.CapasDeTinteSseDelRecord(raw.Record)
                If delRecord.Count > 0 Then
                    preset.SseTintLayers = delRecord
                    preset.HasSseTints = True
                End If
            End If

            ' Se captura `ExplicitHeadTextureFormID`, NO el efectivo: el explícito vale 0 justamente cuando
            ' el TXST salió del default de la RAZA. Copiar el efectivo convertiría ese default en un override
            ' explícito y, al pegarlo sobre un NPC de otra raza, le clavaría la cara de la raza de origen.
            ' Leer `ExplicitHeadTextureFormID` es propio de SSE: en FO4 ese campo puede traer el face TXST de la
            ' plantilla de LooksMenu, así que la rama FO4 (arriba, junto a DOFT/SOFT) lee el FTST del record.
            ' En SSE no existen esas plantillas, así que el explícito ES el FTST.
            ' La traducción al carrier tri-estado es EXPLÍCITA, no una asignación directa: `UInteger` ensancha a
            ' `UInteger?` en silencio (Option Strict está Off) y un Explicit=0 —que es "este NPC no tiene FTST
            ' propio", el caso de arriba— se volvería Some(0) = CLEAR EXPLÍCITO. Copiar la cara de un NPC sin FTST
            ' le borraría el FTST al target al pegarla. 0 ⇒ Nothing preserva la semántica que este bloque ya tenía.
            ' El OVERLAY manda cuando existe, y NO se puede derivar esto del `state`: el state colapsa dos
            ' casos distintos en Explicit=0 — "el NPC no tiene FTST propio" y "el usuario apretó Clear (no FTST)".
            ' Leyendo sólo el state, un Copy Look de una cara con el FTST borrado viajaba como Nothing
            ' (= "preservar") y al pegarla el target se quedaba con SU PROPIO FTST: la cara pegada no se parecía
            ' a la copiada, en silencio. El overlay sí distingue los tres estados, así que se prefiere.
            ' Mismo criterio que los demás carriers SSE de este bloque (SseWeight, SseNam9, SseTintLayers).
            If overlay IsNot Nothing AndAlso overlay.HeadTextureFormIDOverride.HasValue Then
                preset.HeadTextureFormIDOverride = overlay.HeadTextureFormIDOverride
            ElseIf state.ExplicitHeadTextureFormID <> 0UI Then
                ' If/Then, NO el ternario `If(cond, valor, Nothing)`: con un nullable ese ternario resuelve el
                ' tipo dominante a UInteger y convierte el `Nothing` en 0 ⇒ HasValue=True con valor 0 = CLEAR,
                ' justo lo contrario de lo que se quiere. Es la trampa de VB que este proyecto ya se comió antes.
                preset.HeadTextureFormIDOverride = state.ExplicitHeadTextureFormID
            Else
                preset.HeadTextureFormIDOverride = Nothing
            End If

            ' --- F4SE/RaceMenu-only carriers (no record source): overlay only, else leave empty. ---
            If overlay IsNot Nothing Then
                If overlay.BodyMorphsKeyed IsNot Nothing Then
                    Dim bmk As New Dictionary(Of String, Dictionary(Of String, Single))(StringComparer.OrdinalIgnoreCase)
                    For Each kv In overlay.BodyMorphsKeyed
                        Dim inner As New Dictionary(Of String, Single)(StringComparer.OrdinalIgnoreCase)
                        If kv.Value IsNot Nothing Then
                            For Each ik In kv.Value : inner(ik.Key) = ik.Value : Next
                        End If
                        bmk(kv.Key) = inner
                    Next
                    preset.BodyMorphsKeyed = bmk
                End If
                preset.SseBodyOverlays = LooksmenuLoader.CloneSseBodyOverlays(overlay.SseBodyOverlays)
                preset.SseNodeTransforms = LooksmenuLoader.CloneSseNodeTransforms(overlay.SseNodeTransforms)
                ' ⛔ SIN ESTA LÍNEA LA RED DE `ToJslot` NO SE ALCANZA. `RaceMenuPresetMapper.vb:90-95` ya
                ' re-emite las partes de cabeza que no resolvieron, y su propio comentario dice que "HOY
                ' ESTA RAMA NO SE ALCANZA… ese constructor NO copia SseUnresolvedHeadParts". Éste es ese
                ' constructor. El clon de `LooksmenuLoader:806` y `PresetCategoryFilter:205` sí lo copian;
                ' sólo faltaba acá, que es justo el camino de "Save RaceMenu Preset".
                ' MEDIDO sobre los 48 .jslot del usuario: 49 entradas de 14 mods no instalados, en 33 de 48
                ' archivos (SGEyebrows.esp 9, MikanEyes 5, Brows.esp 5, …). Sin esto, abrir uno de esos
                ' presets y guardarlo lo deja sin esas cejas/ojos para siempre.
                ' ⚠️ DIVERGENCIA DELIBERADA, decidida por el usuario (24-ago-2026): el canónico NO conserva
                ' esto. `PresetInterface.cpp:355-365` arma el array recorriendo `npc->headparts` —lo que el
                ' ACTOR tiene— y `:978-987` nunca mete en `presetData->headParts` la que no resuelve, así
                ' que un cargar→aplicar→guardar dentro del propio RaceMenu la pierde igual. Acá se
                ' preserva porque esto es un EDITOR, con el mismo criterio que la app ya aplica al color
                ' de pelo ("PRESERVACIÓN, no invención", LooksmenuLoader.vb:1138-1150).
                ' (La copia de SseUnresolvedHeadParts se mudo a CopyUnresolvedHeadPartsToSnapshot, que
                ' corre FUERA de este gate: el agujero era de los DOS juegos y la ley vive en un solo lado.)
                ' Los elementos de primera persona del .jslot: no se modelan ni se editan, pero sin esta línea el
                ' "Save RaceMenu preset" de una sesión posterior los emitía perdidos.
                preset.SseFirstPersonTransformsRaw = If(overlay.SseFirstPersonTransformsRaw Is Nothing, Nothing,
                                                        New List(Of String)(overlay.SseFirstPersonTransformsRaw))
                preset.SseHairColorRgb = overlay.SseHairColorRgb
                preset.SseSkinOverrides = LooksmenuLoader.CloneSseSkinOverrides(overlay.SseSkinOverrides)
                If overlay.SseSculptHead IsNot Nothing Then
                    Dim sc As New List(Of NPC_SculptVert)(overlay.SseSculptHead.Count)
                    For Each sv In overlay.SseSculptHead
                        sc.Add(New NPC_SculptVert With {.Index = sv.Index, .Dx = sv.Dx, .Dy = sv.Dy, .Dz = sv.Dz})
                    Next
                    preset.SseSculptHead = sc
                End If
                preset.SseSculptParts = LooksmenuLoader.CloneSseSculptParts(overlay.SseSculptParts)
                If overlay.SseCustomMorphs IsNot Nothing Then
                    Dim cms As New List(Of NPC_CustomMorph)(overlay.SseCustomMorphs.Count)
                    For Each cm In overlay.SseCustomMorphs
                        cms.Add(New NPC_CustomMorph With {.Name = cm.Name, .Value = cm.Value})
                    Next
                    preset.SseCustomMorphs = cms
                End If
                If overlay.SseTintTexOverride IsNot Nothing AndAlso overlay.SseTintTexOverride.Count > 0 Then
                    preset.SseTintTexOverride = New Dictionary(Of Integer, String)(overlay.SseTintTexOverride)
                End If
            End If
        End If

        ' ⭐ LO QUE NO SE PUDO RESOLVER, SE PRESERVA — FUERA del gate de juego a proposito: FO4 no
        ' poblaba NINGUNO de los campos (236 identificadores en 201 de 368 presets se perdian al guardar)
        ' y SSE solo poblaba el suyo dentro del bloque de arriba. Ver el doc del helper.
        LooksmenuLoader.CopyUnresolvedHeadPartsToSnapshot(overlay, preset)

        ' BuildPresetFromState produces a complete snapshot of the rendered NPC. By definition
        ' every overlay-replaceable field is "present" in this snapshot, so all Has* flags are
        ' True — the resulting preset, when applied as overlay, fully replaces those fields on
        ' any NPC (including wiping when one of the lists ended up empty after edits).
        ' `Has*` = "el motor escribiría este canal" (LoadPreset, CharGenInterface.cpp:269-645, un try/catch por
        ' canal). El snapshot es el estado completo del NPC renderizado, así que TODOS los canales están
        ' presentes: los tres nuevos (Gender / BodyMorphSliders / FacialMorphIntensity) siguen la misma ley que
        ' los seis de siempre. Sin ellos, el filtro por categoría (PresetCategoryFilter.MotorEscribe) trataría el
        ' Paste Look como "el motor no escribe" y el canal quedaría preservado en vez de reemplazado.
        preset.HasGender = True
        preset.HasFaceTintLayers = True
        preset.HasChargenFaceMorphs = True
        preset.HasBodyMorphValues = True
        preset.HasFaceBoneRegions = True
        preset.HasFacialMorphIntensity = True
        preset.HasHeadPartFormIDs = True
        preset.HasOverlays = True
        preset.HasBodyMorphSliders = True
        ' Origin reset: the line above asserts authority based on "snapshot is complete",
        ' independent of the LM template. So the writer-trackable origin flag stays False —
        ' otherwise a Paste followed by an LM template change in EditBody would erroneously
        ' Retract the HDPTs the snapshot put in (the user didn't ask for that).
        ' LmTemplateInjectedHdptFormIDs likewise stays empty: the HDPTs in HeadPartFormIDs at
        ' this point describe the rendered state, not the template's contribution per se.
        preset.HasHeadPartFormIDsSetByTemplate = False
        preset.LmTemplateInjectedHdptFormIDs.Clear()

        Return preset
    End Function

    ''' <summary>Resuelve layer.TemplateColorIndex (el ColorID del TEND) SOLO por color: gana el
    ''' preset TTEC cuyo CLFM RGB coincide; entre los de igual color desempata el Alpha más cercano
    ''' a la opacidad; sin coincidencia de color → -1 (RGB custom, se usa el TEND directo).
    ''' Delegación a FaceTintInputBuilder.ResolveTemplateColorIndex, única fuente compartida con el
    ''' editor. Formato y comportamiento de LooksMenu ante -1: memoria 60-feature-looksmenu-tints.</summary>
    Private Sub ResolveTemplateColorIdToAbsolute(layer As LooksmenuLoader.CapaDeTintePreset, race As Canon.IRace, isFemale As Boolean)
        If race Is Nothing OrElse layer Is Nothing OrElse layer.Discriminator <> 1US Then Return
        Dim tintGroups = LmCustomTintLoader.Fusionar(race, isFemale, _pluginManager, _ctx.DataPath)
        Dim opt = tintGroups.BuscarOpcion(layer.Index)
        If opt Is Nothing OrElse opt.TemplateColors Is Nothing OrElse opt.TemplateColors.Count = 0 Then Return

        layer.TemplateColorIndex = FaceTintInputBuilder.ResolveTemplateColorIndex(layer.Color, layer.Value / 100.0F, opt, _pluginManager)
    End Sub

    ''' <summary>Compute body-edit availability against the currently rendered NPC and update
    ''' the toolbar button accordingly. Disables the button entirely when no section has any
    ''' editable channel; otherwise the form opens with only the applicable sections visible.</summary>
    Private Sub UpdateEditBodyEnabled()
        Dim avail = ComputeBodyEditAvailability(_renderHost.LastRenderedState, _renderHost.LastRenderData)
        Dim shouldEnable = avail.AnythingAvailable
        If InvokeRequired Then
            Invoke(Sub() ButtonEditBody.Enabled = shouldEnable)
        Else
            ButtonEditBody.Enabled = shouldEnable
        End If
    End Sub

    ''' <summary>Gate ButtonEditOutfit on REAL availability: enabled only when the NPC's race+gender
    ''' has at least one compatible outfit (<see cref="HasAnyOutfitCandidate"/>, early-exit + cached).
    ''' Previously this just checked "the load order has any OTFT", which lit the button for every NPC
    ''' even creatures/robots with zero compatible outfits — the picker then opened empty. The check
    ''' is cached per (race, gender) so it costs a one-time scan per race on the render-complete path
    ''' (background continuation), not every render.</summary>
    Private Sub UpdateEditOutfitEnabled()
        Dim st = _renderHost.LastRenderedState
        Dim shouldEnable As Boolean = st IsNot Nothing AndAlso st.RaceFormID <> 0UI AndAlso
                                      HasAnyOutfitCandidate(st.RaceFormID, st.IsFemale)
        If InvokeRequired Then
            Invoke(Sub() ButtonEditOutfit.Enabled = shouldEnable)
        Else
            ButtonEditOutfit.Enabled = shouldEnable
        End If
    End Sub

    ''' <summary>Gate the NPC (Traits) editor button: enabled whenever a real NPC with a FormID is the currently
    ''' rendered subject (LVLN sub-actors and empty selections leave it off). Unlike the outfit/face/body gates
    ''' there is no per-race content requirement — every NPC record has editable Name/flags/factions/etc.
    ''' Head Parts shares this gate (user order, 23-sep): enabled only with an NPC selected.</summary>
    Private Sub UpdateEditNpcEnabled()
        Dim st = _renderHost.LastRenderedState
        Dim shouldEnable As Boolean = st IsNot Nothing AndAlso st.RootNpcFormID <> 0UI
        If InvokeRequired Then
            Invoke(Sub()
                       ButtonEditNpc.Enabled = shouldEnable
                       ButtonEditHeadParts.Enabled = shouldEnable
                   End Sub)
        Else
            ButtonEditNpc.Enabled = shouldEnable
            ButtonEditHeadParts.Enabled = shouldEnable
        End If
    End Sub

    ''' <summary>Open the multi-tab NPC (Traits) editor over the currently rendered NPC. The editor mutates the
    ''' LIVE in-memory NPC_Data (the render cache instance) only on OK, then we re-render + mark it dirty so the
    ''' preview reflects the edit. See <see cref="NpcEditor_Form"/> for the persistence caveat (ESP write-back is
    ''' a scoped follow-up — the current Save path re-parses the record fresh and would drop these scalar edits).</summary>
    Private Async Sub ButtonEditNpc_Click(sender As Object, e As EventArgs) Handles ButtonEditNpc.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonEditNpc_Click")
        If _renderHost.LastRenderedState Is Nothing Then Return
        Dim st = _renderHost.LastRenderedState
        Dim npcFormID = st.RootNpcFormID
        If npcFormID = 0UI Then Return
        Dim npc As NPC_Data = Nothing
        If Not _ctx.NpcCache.TryGetValue(npcFormID, npc) OrElse npc Is Nothing Then Return

        ' ⛔⛔ LA FOTO DEL COMMIT, antes de abrir. El editor muta EN VIVO al aceptar -- record, bit, override y
        ' el overlay de los atuendos -- y un re-render que falla despues dejaba al NPC a medio camino: con la
        ' edicion aplicada en memoria y un cartel que no decia nada de eso. Es el invariante que ya cumplian la
        ' puerta del overlay y Edit Outfit: fallar deja al NPC COMO ESTABA.
        Dim deshacer = FotoParaDeshacerElEditorDeNpc(npc, npcFormID)

        Using dlg As New NpcEditor_Form(Me, npc, npcFormID, st.RaceFormID, st.IsFemale, AddressOf _ctx.GetParsedNpc)
            If dlg.ShowDialog(Me) <> DialogResult.OK OrElse Not dlg.HasChanges Then Return
            Dim fallo = Await PublicarEdicionDelEditorDeNpcAsync(npc, npcFormID, dlg, deshacer)
            If fallo IsNot Nothing Then
                MessageBox.Show($"Failed to render NPC edit: {fallo.Message}{vbCrLf}The edit was reverted.", "NPC Editor",
                                MessageBoxButtons.OK, MessageBoxIcon.Error)
            End If
        End Using
    End Sub

    ''' <summary>⛔⛔ LA FOTO del NPC Editor, tomada ANTES de abrirlo, y su deshacer. El deshacer repone record (con el bit),
    ''' override y atuendos del overlay desde la foto, y los TINTES del overlay por el deshacer de su SEDE
    ''' (<see cref="LlevarTintesVistosAlOverlay"/>), que el editor expone en <c>NpcEditor_Form.DeshacerTintesDelOverlay</c>.
    ''' <para>⛔ RONDA 6 (rev-22): antes el editor tiraba ese deshacer y este camino no reponia <c>HasSseTints</c> ni
    ''' <c>SseTintLayers</c> de un overlay PREVIO que no declaraba capas: el re-render fallaba, el record volvia a heredar
    ''' (bit 0 arriba) y el overlay se quedaba con las TINI del terminal, o sea el NPC NO quedaba como estaba.</para></summary>
    Friend Function FotoParaDeshacerElEditorDeNpc(npc As NPC_Data, npcFormID As UInteger) As Action(Of NpcEditor_Form)
        Dim fotoDelRecord = npc.Record.Copia()
        Dim overrideAntes = TryGetNpcRecordOverride(npcFormID)
        Dim fotoDelOverride = If(overrideAntes Is Nothing, Nothing, overrideAntes.ClonarParaDeshacer())
        Dim presetAntes = NpcRecordOverlay.OverlayDeAutoria(npcFormID, _appliedPresets)
        Dim doftAntes As UInteger? = If(presetAntes Is Nothing, Nothing, presetAntes.DefaultOutfitFormIDOverride)
        Dim softAntes As UInteger? = If(presetAntes Is Nothing, Nothing, presetAntes.SleepOutfitFormIDOverride)
        Return Sub(dlg As NpcEditor_Form)
                   ' Primero los tintes: el deshacer de la sede repone las dos propiedades sobre la MISMA instancia (o saca
                   ' el overlay que instalo); despues la foto repone lo demas.
                   Dim deshacerTintes As Action = If(dlg Is Nothing, Nothing, dlg.DeshacerTintesDelOverlay)
                   If deshacerTintes IsNot Nothing Then deshacerTintes()
                   npc.Record = fotoDelRecord
                   SetNpcRecordOverride(npcFormID, fotoDelOverride)
                   If presetAntes Is Nothing Then
                       ' El editor pudo haber creado un overlay solo para los atuendos.
                       _appliedPresets.Remove(npcFormID)
                   Else
                       presetAntes.DefaultOutfitFormIDOverride = doftAntes
                       presetAntes.SleepOutfitFormIDOverride = softAntes
                       _appliedPresets(npcFormID) = presetAntes
                   End If
                   ' ⛔ RONDA 8 (rev-28): sin `RefrescarCachesDerivados` aca. El UNICO llamador de este deshacer es el
                   ' `Catch` de `PublicarEdicionDelEditorDeNpcAsync`, que a continuacion corre `RefrescarArbolTrasEditarNpc`
                   ' (la sede: caches derivados, filtro, repoblado y foco) con la foto ya repuesta.
               End Sub
    End Function

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (RONDA 6, rev-22): reemplaza el re-render del commit del NPC Editor (Nothing = el real,
    ''' <c>LoadNPCOnDemandAsyncFromExisting</c>). Un arnes la usa para FORZAR la excepcion y medir el deshacer.</summary>
    Friend ReRenderDelEditorDeNpcParaArnes As Func(Of NPC_Data, Task) = Nothing
#End If

    ''' <summary>El COMMIT del NPC Editor tras un OK con cambios: caches derivados, filtro, arbol y re-render. Si el
    ''' re-render tira, corre <paramref name="deshacer"/> (la foto de <see cref="FotoParaDeshacerElEditorDeNpc"/>) y
    ''' devuelve la excepcion; Nothing = publicado.</summary>
    Friend Async Function PublicarEdicionDelEditorDeNpcAsync(npc As NPC_Data, npcFormID As UInteger, dlg As NpcEditor_Form,
                                                             deshacer As Action(Of NpcEditor_Form)) As Task(Of Exception)
        ' OK with real changes: the live NPC_Data was mutated in place — re-render + mark dirty.
        RefrescarArbolTrasEditarNpc(npc, npcFormID)
        Try
#If DEBUG Then
            If ReRenderDelEditorDeNpcParaArnes IsNot Nothing Then
                Await ReRenderDelEditorDeNpcParaArnes(npc)
            Else
#End If
                Dim requestVersion = Interlocked.Increment(_previewRequestVersion)
                Await LoadNPCOnDemandAsyncFromExisting(npc, requestVersion)
#If DEBUG Then
            End If
#End If
            MarkNpcDirty(npcFormID, _renderHost)
            Return Nothing
        Catch ex As Exception
            ' ⛔ UNA sede de deshacer: la foto, con los tintes por la sede del traslado.
            deshacer(dlg)
            ' ⛔ RONDA 7 (rev-27): y el ARBOL como estaba. El refresco de arriba ya repoblo con el nombre EDITADO (etiqueta
            ' y posicion); la foto repone el record pero no el arbol, que es texto COPIADO al repoblar. La MISMA sede.
            RefrescarArbolTrasEditarNpc(npc, npcFormID)
            Return ex
        End Try
    End Function

    ''' <summary>La sede UNICA del refresco del arbol tras el NPC Editor: caches derivados, filtro, repoblado y foco. La
    ''' llaman el commit (con la edicion) y su deshacer (con la foto repuesta).</summary>
    Private Sub RefrescarArbolTrasEditarNpc(npc As NPC_Data, npcFormID As UInteger)
        ' Los TRES caches derivados del record: el editor le puede haber cambiado el
        ' nombre visible, y de ese nombre salen la etiqueta del nodo, el texto que busca el
        ' filtro y la CLAVE CON LA QUE SE ORDENA LA LISTA. Sin esto, renombrar "Aaa" a "Zzz"
        ' repinta el árbol con el nodo todavía en la posición de "Aaa". Es el mismo refresco por
        ' FormID que hace el readback del Save.
        ' ⛔ RONDA 11 (aud-02): y los nombres HEREDADOS de todos. El FULL editado puede ser el que otro NPC hereda por Base
        ' Data (o dejar de heredarlo, si el editor le bajo el bit): su fila y su texto buscable salen de
        ' `_nombresHeredados`, que ahora lee la cache de la sesion. Se rehace por la sede de la carga y se refrescan los
        ' caches derivados de los que cambiaron (sin ordenar de a uno; ordena el refresco del editado, al final).
        ' ⛔ RONDA 12 (rev-32): por LA SEDE del refresco de la sesion, que lee la cache tal cual (no la siembra: eso
        ' re-instalaba la instancia mutada que Reset habia descartado).
        RefrescarSesionTrasCambioDeRecords(npc)
        RefrescarCachesDerivados(npc)
        ' El editor puede haber cambiado RNAM/head parts/outfit, o sea todo lo que el filtro
        ' avanzado cachea por NPC. El readback del Save ya lo tiraba; este camino no, y ahora que
        ' repuebla consumiria el cache sucio: con `race:ghoul` activo, un NPC que acaba de pasar a
        ' ghoul no aparecería.
        _filterIndex?.InvalidateNpcState()
        ' ⛔ Y SE REPUEBLA EL ARBOL. Refrescar los caches NO alcanza: `FilaDeArbol.Texto` es un
        ' String que `PopulateNPCTree` COPIÓ al construir la fila, no algo que se derive del `Tag`
        ' al dibujar, así que un `Invalidate` redibuja el MISMO texto viejo. Y además el renombre
        ' cambia la clave de orden ⇒ la fila tiene que MOVERSE de lugar, cosa que reescribir el
        ' texto tampoco haría. Este camino no tenía NINGÚN disparador de repoblado: el usuario
        ' editaba el nombre, aceptaba, y el árbol seguía mostrando el viejo.
        PopulateNPCTree(_pendingTreeFilter)
        ' Y se vuelve a enfocar el NPC editado: repoblar lo saca de la vista si su grupo quedo
        ' cerrado, y el usuario perderia de vista justamente lo que acaba de editar.
        TreeViewNPCs.EnfocarClave($"NPC_{npcFormID:X8}")
    End Sub

    ''' <summary>Que puede ofrecer el editor de cuerpo para este NPC, segun el RACE y las shapes de cuerpo
    ''' cargadas. Cada seccion gatea por separado: una raza como Ghoul o PowerArmorRace puede no declarar BSMS
    ''' WeightScale ni RangeModifier en ningun hueso, y entonces esa seccion no tiene efecto en el motor y se
    ''' oculta.
    ''' <para>HasMwgt = hay al menos una entrada WeightScale en un hueso del genero. HasMrsv = idem
    ''' RangeModifier, que es solo Y/Z, asi que su ausencia significa que el MRSV no hace nada para esa raza.
    ''' BodySlideSliders = union de los nombres de morph de los .tri PIRT de todas las shapes de cuerpo, sin los
    ''' nombres reservados de peso; vacio = no hay .tri de cuerpo cargado.</para></summary>
    Private Structure BodyEditAvailability
        Public HasMwgt As Boolean
        Public HasMrsv As Boolean
        ' SSE-only: the vanilla body weight (NAM7 → _0/_1 LERP) is always editable on a Skyrim NPC even when
        ' the FO4 MWGT/MRSV BSMS channels are absent. Lets the Edit Body button enable so the SSE weight
        ' editor is reachable. Always False on FO4 (the FO4 gate is unchanged).
        Public HasSseWeight As Boolean
        ' Height (NAM6 / NAM4) is a plain NPC_ subrecord every actor carries, in BOTH games — unlike the
        ' MWGT/MRSV channels, which depend on the RACE declaring BSMS bones. So the Height section alone is
        ' reason enough to open the editor: without this the field would be unreachable for creatures, robots
        ' and any race without weight-scale bones. Same rationale as HasSseWeight above.
        Public HasHeight As Boolean
        Public BodySlideSliders As List(Of String)
        Public ReadOnly Property AnythingAvailable As Boolean
            Get
                Return HasMwgt OrElse HasMrsv OrElse HasSseWeight OrElse HasHeight OrElse (BodySlideSliders IsNot Nothing AndAlso BodySlideSliders.Count > 0)
            End Get
        End Property
    End Structure

    ''' <summary>Compute body-edit availability for the currently rendered NPC. RACE BSMS flags
    ''' come from the gender-matching BoneData block (or any block, falling back if the gendered
    ''' one is empty). BodySlide sliders come from BodySlideTriResolver enumerating across the
    ''' loaded shapes' PIRT .tri files.</summary>
    Private Function ComputeBodyEditAvailability(state As NPCVisualState, renderData As PreviewResolutionResult) As BodyEditAvailability
        Dim avail As New BodyEditAvailability With {.BodySlideSliders = New List(Of String)}
        If state Is Nothing Then Return avail

        ' RACE BSMS scan — match by gender first, fall back to any block (some races only declare
        ' one block shared between genders).
        Dim raceRec = If(state.RaceFormID <> 0UI, _pluginManager.GetRecord(state.RaceFormID), Nothing)
        If raceRec IsNot Nothing AndAlso raceRec.Header.Signature = "RACE" Then
            ' Bone Data (BSMP/BMMP/BSMB/BSMS) es exclusivo de Fallout 4 — Skyrim no lo declara en RACE.
            Dim raceFo4 = TryCast(_ctx.ParseRaceCanonCached(raceRec), Canon.RaceFO4)
            If raceFo4 IsNot Nothing Then
                Dim targetGender As UInteger = If(state.IsFemale, 1UI, 0UI)
                Dim nb = raceFo4.BoneScaleData
                Dim chosen = nb.FirstOrDefault(Function(bd) bd.BoneWeightScaleDataWeightScaleTargetGender = targetGender)
                If chosen Is Nothing OrElse (chosen.BoneWeightScales.Count = 0 AndAlso chosen.BoneRangeModifiers.Count = 0) Then
                    chosen = nb.FirstOrDefault(Function(bd) bd.BoneWeightScales.Count > 0 OrElse bd.BoneRangeModifiers.Count > 0)
                End If
                If chosen IsNot Nothing Then
                    avail.HasMwgt = chosen.BoneWeightScales.Count > 0
                    avail.HasMrsv = chosen.BoneRangeModifiers.Count > 0
                End If
            End If
        End If

        If renderData IsNot Nothing AndAlso renderData.Shapes IsNot Nothing Then
            avail.BodySlideSliders = BodySlideTriResolver.EnumerateSliderNames(
                renderData.Shapes, renderData.MeshDictKeys)
        End If

        ' SSE: body weight (NAM7) is always an editable channel — surface the editor even for races
        ' with no BSMS MWGT/MRSV and no BodySlide .tri. Gated on the session game (mirror the _isSSE idiom).
        If Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then
            avail.HasSseWeight = True
        End If

        ' NAM6/NAM4 exist on every NPC_ in both games — nothing to probe, the Height section is always live.
        avail.HasHeight = True

        Return avail
    End Function

    ''' <summary>Open the body editor for the currently selected NPC. Modal — live edits flow
    ''' through the LooksMenu overlay (_appliedPresets) and a granular repaint callback. OK
    ''' commits the live state; Cancel restores the snapshot the form took at open time.
    ''' Sections are pre-gated against RACE BSMS and the loaded body .tri.</summary>
    Private Async Sub ButtonEditBody_Click(sender As Object, e As EventArgs) Handles ButtonEditBody.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonEditBody_Click")
        If _renderHost.LastRenderedState Is Nothing OrElse _renderHost.LastRenderData Is Nothing Then Return

        Dim avail = ComputeBodyEditAvailability(_renderHost.LastRenderedState, _renderHost.LastRenderData)
        If Not avail.AnythingAvailable Then
            ' Defensive only, and now unreachable in practice: HasHeight is unconditionally True, so every
            ' NPC has at least the Height section. Kept so a future channel-gating change can't silently
            ' open an editor with nothing in it.
            MessageBox.Show("This NPC has no editable body channels available.",
                            "Edit Body", MessageBoxButtons.OK, MessageBoxIcon.Information)
            Return
        End If

        ' Capture the NPC's current effective values so the editor can seed its sliders rather
        ' than showing zeros for a freshly-loaded NPC. We pull from state.WeightX (already
        ' resolved through ApplyRaceFallbacks + overlay) and from the post-overlay NPC_Data
        ' for MRSV.
        Dim modelNpcFormID = NpcStateFactory.FaceAppearanceSourceFormID(_renderHost.LastRenderedState)
        ' ⛔ La siembra del editor sale de LO QUE SE VE, igual que el resto: ver `AplicarOverlayDeDibujo`.
        Dim effectiveNpc = AplicarOverlayDeDibujo(_renderHost.LastRenderedState)
        Dim initial As New EditBody_Form.InitialValues With {
            .Thin = _renderHost.LastRenderedState.WeightThin,
            .Muscular = _renderHost.LastRenderedState.WeightMuscular,
            .Fat = _renderHost.LastRenderedState.WeightFat
        }
        If effectiveNpc IsNot Nothing Then
            Dim regiones = effectiveNpc.Record.ValoresDeRegionCorporal()
            For i = 0 To Math.Min(4, regiones.Count - 1)
                initial.Mrsv(i) = regiones(i)
            Next
        End If
        ' SSE body weight (NAM7). Read the overlay-applied effective weight so the editor's SSE weight
        ' slider opens at the NPC's current value (default 100 when unset / not SSE). Harmless on FO4
        ' (NAM7 Unused there; the editor's SSE section is never built).
        If effectiveNpc IsNot Nothing AndAlso effectiveNpc.Record.TienePesoDeSkyrim() Then
            initial.SseWeight = effectiveNpc.Record.PesoDeSkyrim()
        End If
        ' Height (NAM6 / NAM4). Absent subrecord ⇒ 1.0 (engine default). Then let an already-authored override
        ' win, so reopening the editor shows the pending edit instead of re-seeding the stale record value.
        ' ⛔⛔ PUNTO 16 (D6): la altura sale de LA BASE DEL MISMO ESTADO QUE SE ESTA DIBUJANDO
        ' (`LastRenderedState.RecordBase` = el record propio con el bucket 0 copiado del terminal que eligio ESTE
        ' render, hoja de lista incluida). NAM6/NAM4 viajan por el bit 0 (`MaterializeTraits`: `PonerAltura` /
        ' `PonerAlturaMaxima`). Antes se sembraba desde el caminante del PANEL DE DETALLE, que elegia su propia hoja
        ' de lista (la primera entrada): un heredero de lista abria el editor con la altura de OTRO actor que el del
        ' preview.
        Dim rootFidForHeight = _renderHost.LastRenderedState.RootNpcFormID
        Dim baseForHeight = _renderHost.LastRenderedState.RecordBase
        If baseForHeight IsNot Nothing AndAlso baseForHeight.Record IsNot Nothing Then
            If baseForHeight.Record.TieneAltura() Then
                initial.HeightMin = baseForHeight.Record.Altura()
                initial.HasHeightMin = True
            End If
            If baseForHeight.Record.TieneAlturaMaxima() Then
                initial.HeightMax = baseForHeight.Record.AlturaMaxima()
                initial.HasHeightMax = True
            End If
        End If
        Dim ovForHeight = TryGetNpcRecordOverride(rootFidForHeight)
        If ovForHeight IsNot Nothing Then
            ' An authored override makes the subrecord present-to-be, so it counts as "carried" for the
            ' editor's cross-clamp / write gating.
            If ovForHeight.HeightMin.HasValue Then
                initial.HeightMin = ovForHeight.HeightMin.Value
                initial.HasHeightMin = True
            End If
            If ovForHeight.HeightMax.HasValue Then
                initial.HeightMax = ovForHeight.HeightMax.Value
                initial.HasHeightMax = True
            End If
        End If

        ' BodySlide sliders that the overlay (or a previously loaded preset) already carries —
        ' open at those values; otherwise zero. There is no record-level source for these.
        Dim existingPreset = NpcRecordOverlay.OverlayDeAutoria(_renderHost.LastRenderedState.RootNpcFormID, _appliedPresets)
        If existingPreset IsNot Nothing Then
            For Each kv In existingPreset.BodyMorphSliders
                initial.BodySlide(kv.Key) = kv.Value
            Next
        End If

        Dim mainGore As Boolean = CheckBoxRenderGore.Checked
        Using dlg As New EditBody_Form(_renderHost.LastRenderedState.RootNpcFormID,
                                       _appliedPresets,
                                       avail.HasMwgt, avail.HasMrsv,
                                       avail.BodySlideSliders,
                                       initial,
                                       Me,
                                       mainGore,
                                       _renderHost.LastRenderedState.RaceFormID,
                                       _renderHost.LastRenderedState.IsFemale,
                                       _renderHost.LastRenderedState.SkinFormID)
            dlg.ShowDialog(Me)
            ' Phase D: reload MainForm preview only when the user committed via OK. Cancel
            ' already rolled back the overlay; without an explicit MainForm render during the
            ' modal session, our preview is still in the pre-edit state — no reload needed.
            If dlg.DialogResult = DialogResult.OK AndAlso dlg.HasUncommittedChanges Then
                ' ⛔ LA PUERTA: lo que el editor dejo en el overlay puede haber cambiado una categoria que este
                ' NPC HEREDA; si asi fue, se lo desprende. Compara contra el overlay PRE-DIALOGO, que es el
                ' mismo clon que usa el rollback de Cancel.
                ' ⛔ La ALTURA entra por la MISMA puerta: es un canal heredable (NAM6/NAM4) que no viaja
                ' en el overlay, así que se anuncia con `cambioExtra`. Antes el editor la latcheaba solo y
                ' un "No" no la deshacía.
                Dim falloEditor = AutorearOverlay(_renderHost.LastRenderedState.RootNpcFormID,
                                                  NpcRecordOverlay.OverlayDeAutoria(_renderHost.LastRenderedState.RootNpcFormID, _appliedPresets),
                                                  dlg.OverlayPrevio,
                                                  cambioExtra:=If(dlg.HayAlturaPendiente, "Height (NAM6/NAM4)", Nothing))
                If falloEditor IsNot Nothing Then
                    MessageBox.Show(Me, falloEditor, "Changes not applied", MessageBoxButtons.OK, MessageBoxIcon.Warning)
                ElseIf dlg.HayAlturaPendiente Then
                    ' ⛔ Sólo si la puerta dijo que sí. Si devolvió motivo —cancelado o cadena rota— la
                    ' altura NO se escribe, que es justo lo que el cartel le promete al usuario.
                    Dim ovAltura = TryGetNpcRecordOverride(_renderHost.LastRenderedState.RootNpcFormID)
                    If ovAltura Is Nothing Then ovAltura = New NpcRecordOverride()
                    If dlg.AlturaPendienteMin.HasValue Then ovAltura.HeightMin = dlg.AlturaPendienteMin.Value
                    If dlg.AlturaPendienteMax.HasValue Then ovAltura.HeightMax = dlg.AlturaPendienteMax.Value
                    SetNpcRecordOverride(_renderHost.LastRenderedState.RootNpcFormID, ovAltura)
                End If
                MarkNpcDirty(_renderHost.LastRenderedState.RootNpcFormID, _renderHost)
                Try
                    Await RenderInHostAsync(_renderHost, _renderHost.LastRenderedState.RootNpcFormID)
                Catch ex As Exception
                    Logger.LogLazy(Function() $"[EDITOR] post-edit MainForm re-render failed: {ex.GetType().Name}: {ex.Message}")
                End Try
            End If
        End Using
    End Sub

    ' ⛔ NOTA HISTORICA, no la doc del handler de abajo. El boton "ARMA Editor" se RETIRO (lo dice
    ' el propio texto): el miembro que esto describia no existe.
    ' Open the standalone ARMA Editor (Armor Addon authoring). The editor mutates the MainForm
    ' ARMA/MSWP draft lists only; the existing Save ESP flow persists them. Passes the currently-rendered
    ' NPC as the preview context (or 0 = no preview) plus its race/gender so a new ARMA pre-fills the right
    ' race and the WYSIWYG preview equips on the right body. After close, the drafts are already registered;
    ' the OutfitPicker's item list reads ARMO drafts LIVE so nothing to rebuild here.

    ' Open the Edit Outfit picker (NPC.DOFT override) for the current NPC. The picker renders
    ' its WYSIWYG preview through the SAME pipeline as this viewer (<see cref="PreviewOutfitInHostAsync"/>)
    ' but into ITS OWN host with a host-scoped override — it never touches the shared overlay
    ' (_appliedPresets) nor the main preview, so cancel is inherently non-destructive (nothing to undo).
    ' On OK the chosen value is committed to the overlay and the MAIN preview reloads. Picker return:
    '   Nothing → "(record default)" (clear override, preserve raw NPC.DOFT)
    '   Some(0) → "(no outfit)"
    '   Some(fid) → OTFT / draft override.
    Private Async Sub ButtonEditOutfit_Click(sender As Object, e As EventArgs) Handles ButtonEditOutfit.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonEditOutfit_Click")
        If _renderHost.LastRenderedState Is Nothing Then Return
        Dim st = _renderHost.LastRenderedState
        Dim npcFormID = st.RootNpcFormID
        Dim npc As NPC_Data = Nothing
        If Not _ctx.NpcCache.TryGetValue(npcFormID, npc) OrElse npc Is Nothing Then Return

        ' ⛔⛔ LA BASE DEL PICKER ES EL BUCKET INVENTORY, no el modelo. Aca se leia el DOFT del record de
        ' `ModelSourceFormID`, que es una fuente VISUAL (de quien salen cara y cuerpo) y puede no ser el
        ' terminal de Inventory. El "(record default)" del picker es lo que el motor le deja al NPC sin override.
        Dim inventoryBase = NpcTemplateMaterializer.ResolveEffectiveSourceForEditor(
            npc, NPC_TemplateCategory.Inventory, AddressOf _ctx.GetParsedNpc, HojaDeListaPara(npc.FormID), NpcTemplateHelpers.FirmaDeRecord(_pluginManager))
        Dim baseOutfit As UInteger = If(inventoryBase Is Nothing OrElse inventoryBase.Record Is Nothing,
                                        npc.Record.DefaultOutfit, inventoryBase.Record.DefaultOutfit)

        Dim raceRec = If(st.RaceFormID <> 0UI, _pluginManager.GetRecord(st.RaceFormID), Nothing)
        Dim raceEditorID = If(raceRec IsNot Nothing, raceRec.EditorID, "?")

        Using dlg As New OutfitPicker_Form(Me, npcFormID, _appliedPresets, st, raceEditorID, st.DefaultOutfitFormID, baseOutfit)
            ' Cancel: the picker rendered only into its own host; the main preview + overlay were never
            ' touched, so there is nothing to undo.
            If dlg.ShowDialog(Me) <> DialogResult.OK Then Return

            Dim result As UInteger? = dlg.SelectedOutfitOverride
            Dim previousOverlay = NpcRecordOverlay.OverlayDeAutoria(npcFormID, _appliedPresets)
            Dim priorOutfitOverride As UInteger? = If(previousOverlay IsNot Nothing,
                                                      previousOverlay.DefaultOutfitFormIDOverride, Nothing)

            ' "Did the NPC change?" = "did the effective outfit change?". The picker's "Edit armor..." authors
            ' ARMA/ARMO DRAFTS without changing which outfit is worn; those drafts persist via their own IsDirty,
            ' so an unchanged pick must NOT mark the NPC dirty -- but it still re-renders, because drafts are
            ' read live and a draft edit changes how the SAME outfit looks.
            Dim effectiveBefore As UInteger = If(priorOutfitOverride.HasValue, priorOutfitOverride.Value, baseOutfit)
            Dim effectiveAfter As UInteger = If(result.HasValue, result.Value, baseOutfit)
            Dim outfitChanged As Boolean = (effectiveBefore <> effectiveAfter)

            ' ⛔⛔ POR LA PUERTA, como Load y Paste. Aca se escribia el override directo sobre el overlay: un
            ' heredero de Inventory quedaba con el bit arriba y el motor le pisaba el atuendo al cargar. La
            ' puerta pregunta, resuelve la cadena una vez, materializa, congela la foto y devuelve el deshacer.
            ' Se trabaja sobre un CLON del overlay: el anterior queda intacto para que el rollback lo reponga.
            Dim deshacer As Action = Nothing
            If outfitChanged Then
                Dim nuevoOverlay = If(previousOverlay Is Nothing, New LooksmenuLoader.LooksmenuPreset(),
                                      LooksmenuLoader.ClonePreset(previousOverlay))
                nuevoOverlay.DefaultOutfitFormIDOverride = result
                Dim desprendio As Boolean = False
                Dim fallo = AutorearOverlay(npcFormID, nuevoOverlay, previousOverlay, desprendio, deshacer)
                If fallo IsNot Nothing Then
                    ' La puerta ya repuso el overlay en sus dos salidas de fallo; se repinta lo de antes.
                    MessageBox.Show(Me, fallo, "Outfit not applied", MessageBoxButtons.OK, MessageBoxIcon.Warning)
                    Try
                        Dim restoreVersion = Interlocked.Increment(_previewRequestVersion)
                        Await LoadNPCOnDemandAsyncFromExisting(npc, restoreVersion)
                    Catch
                    End Try
                    Return
                End If
            End If

            Try
                Dim requestVersion = Interlocked.Increment(_previewRequestVersion)
                Await LoadNPCOnDemandAsyncFromExisting(npc, requestVersion)
                If outfitChanged Then MarkNpcDirty(npcFormID, _renderHost)
            Catch ex As Exception
                ' ⛔⛔ El rollback COMPLETO: si la puerta desprendio, `deshacer` repone record, bit, override y
                ' overlay juntos. Reponer solo el overlay dejaba al NPC desprendido y sin su atuendo.
                If deshacer IsNot Nothing Then
                    deshacer()
                ElseIf outfitChanged Then
                    RestaurarOverlay(npcFormID, previousOverlay)
                End If
                MessageBox.Show($"Failed to render outfit: {ex.Message}{vbCrLf}Outfit reverted.",
                                "Edit Outfit", MessageBoxButtons.OK, MessageBoxIcon.Error)
            End Try
        End Using
    End Sub

    ' (The standalone "ARMA Editor" / "ARMO Editor" toolbar buttons were removed — armor authoring is now reached
    ' from the Edit Outfit dialog's "Edit armor" button, and ARMA via the ARMO editor's addon "Edit ARMA…".)

    ' =====================================================================
    ' Edit Face — toolbar enable + dialog launch
    ' =====================================================================


    ''' <summary>Gate de ButtonEditFace: EXACTAMENTE el mismo que impide bakear, en los dos juegos —
    ''' <see cref="RaceUtil.RaceSupportsFaceGen"/> (RACE.DATA bit 0x2). Si la raza bakea, se edita; si no,
    ''' no. Una sola regla, sin rama por juego y sin condiciones extra: cualquier gate MÁS estricto que el
    ''' del bake bloquea ediciones legítimas, y cualquiera MÁS laxo deja producir datos que el motor
    ''' ignora.</summary>
    Private Sub UpdateEditFaceEnabled()
        ' UNA sola regla, SIN rama por juego: si la raza bakea, se puede editar. Es el MISMO gate que usan el
        ' bake y la recolección de head parts (RACE.DATA bit 0x2), y la fuente del FormID también coincide
        ' porque las dos pasan por la raza EFECTIVA del editor.
        ' NO volver a los dos gates viejos: uno abría el editor sobre razas sin facegen (y como OnOk marca
        ' dirty, esos datos que el motor ignora acababan en el ESP); el otro exigía además que la RACE
        ' tuviera contenido autorado, y era MÁS estricto que el bake — el editor deja añadir head parts de
        ' todo el load order, así que "la raza no autora nada" no implica "no hay nada que editar".
        Dim shouldEnable As Boolean = False
        If _renderHost.LastRenderedState IsNot Nothing AndAlso _renderHost.LastRenderData IsNot Nothing Then
            shouldEnable = RaceUtil.RaceSupportsFaceGen(_renderHost.LastRenderedState.RaceFormID, _pluginManager)
        End If
        ' Build CharGen also enables for a multi-selection: the batch resolves + skips per NPC, so it
        ' must NOT be gated on the single rendered NPC's face-edit availability (the random pick could
        ' be an NPC with no facegen while others in the set have it). Edit Face stays single-NPC.
        Dim multiSel = _selectedNpcFormIDs.Count >= 2
        If InvokeRequired Then
            Invoke(Sub()
                       ButtonEditFace.Enabled = shouldEnable
                       ButtonBuildCharGen.Enabled = shouldEnable OrElse multiSel
                   End Sub)
        Else
            ButtonEditFace.Enabled = shouldEnable
            ButtonBuildCharGen.Enabled = shouldEnable OrElse multiSel
        End If
    End Sub

    ''' <summary>Abre el editor de head parts. El botón sólo se habilita con un NPC seleccionado
    ''' (orden del usuario, 23-sep; gate en <see cref="UpdateEditNpcEnabled"/>). Decisión F del usuario
    ''' (20-sep): el botón va acá, al lado de <c>Outfit</c>, y separado de Edit Face.
    ''' <para>El contexto (NPC / raza / género) sale del ÚLTIMO estado renderizado, que es la misma
    ''' fuente que usan Edit Face y Edit Outfit: así los tres hablan del mismo sujeto.</para></summary>
    Private Async Sub ButtonEditHeadParts_Click(sender As Object, e As EventArgs) Handles ButtonEditHeadParts.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonEditHeadParts_Click")
        ' ⛔⛔ EL SUJETO ES EL DEL ÚLTIMO RENDER, que es la LEY DE LA CASA: `ButtonEditFace_Click` hace
        ' exactamente esto (`If _renderHost.LastRenderedState Is Nothing Then Return`) y `EditBody_Form`
        ' también. El sujeto de un editor es EL QUE ESTÁ EN PANTALLA, y eso es coherente: el preview
        ' principal no se limpia al deseleccionar, así que si el editor dijera «no hay NPC» mientras la
        ' ventana muestra a Piper, estaría contradiciendo lo que el usuario ve.
        '
        ' ⛔ ACÁ HABÍA UN CHEQUEO CONTRA `_selectedNpcFormIDs` Y LO SAQUÉ. Lo puse para arreglar «me
        ' aparece el NPC viejo» y lo que hice fue introducir un defecto INTERMITENTE —el usuario lo
        ' reportó como «a veces dice NO HAY NPC cuando sí lo hay»—, porque ese conjunto lo llena OTRO
        ' manejador (`TreeViewNPCs_SeleccionCambiada`) y el doc de `TreeViewNPCs_FilaEnfocada` dice,
        ' textual, que «el orden entre "cambió el foco" y "cambió la selección" no está garantizado».
        ' O sea: una segunda noción de «sujeto actual», en carrera con la del render. Una ley, una sede.
        Dim npcFid As UInteger = 0UI, raceFid As UInteger = 0UI, esFem As Boolean = False
        Dim st = _renderHost?.LastRenderedState
        If st IsNot Nothing Then
            npcFid = st.RootNpcFormID
            raceFid = st.RaceFormID
            esFem = st.IsFemale
        End If
        ' ⛔⛔ TODO ADENTRO DEL `Using`, igual que los OTROS TRES (censo: `EditFace_Form` :12155,
        ' `EditBody_Form` y `OutfitPicker_Form` — los tres recargan antes del `End Using`). Acá la recarga
        ' estaba DESPUÉS del `End Using`, o sea después de `dlg.Dispose()`: el render del preview principal
        ' arrancaba con la ventana del modal ya destruida y en medio de la tormenta de activación/repaint
        ' que eso dispara. Ninguno de los otros editores hace eso.
        Using dlg As New HeadPartEditor_Form(Me, npcFid, raceFid, esFem)
            dlg.ShowDialog(Me)
            ' ⛔⛔ LA RECARGA ES CONDICIONAL, igual que en `EditBody_Form` y `EditFace_Form`, y su
            ' comentario dice por qué: «Cancel already rolled back the overlay; without an explicit
            ' MainForm render during the modal session, our preview is still in the pre-edit state — no
            ' reload needed». Acá se recargaba SIEMPRE, también con Cancel: un re-render que los otros
            ' editores NO hacen, sobre un preview que ya estaba bien.
            Dim huboCambios As Boolean = (dlg.DialogResult = DialogResult.OK) AndAlso dlg.HuboCambios
            ' El editor commitea vivo, así que al cerrar puede haber un borrador nuevo o editado: se
            ' invalida el estado por NPC del filtro (su faceta pudo cambiar) y se RECARGA EL RENDER.
            '
            ' ⛔⛔ SE RECARGA COMO LO HACE `EditBody_Form`: `Await RenderInHostAsync(_renderHost, <npc>)`.
            ' Acá había `RenderFromCurrentSelection()` y está MAL: ése es el camino completo de la
            ' SELECCIÓN —hace `ClearPreviewImmediate()`, vuelve a resolver el nodo del árbol y re-sortea
            ' las listas niveladas—, o sea que no recarga el NPC que se estaba editando: rearma el
            ' contexto desde cero. `RenderInHostAsync` recarga EL MISMO NPC en EL MISMO host.
            _filterIndex?.InvalidateNpcState()
            If huboCambios AndAlso npcFid <> 0UI AndAlso _renderHost IsNot Nothing Then
                Try
                    Await RenderInHostAsync(_renderHost, npcFid)
                Catch ex As Exception
                    Logger.LogLazy(Function() $"[HDPT] recarga del render principal falló: {ex.GetType().Name}: {ex.Message}")
                End Try
            End If
        End Using
    End Sub

    Private Async Sub ButtonEditFace_Click(sender As Object, e As EventArgs) Handles ButtonEditFace.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonEditFace_Click")
        ' Game-gated inside EditFace_Form (_isSSE): SSE drives the NAM9/NAMA + sculpt + tint + .jslot path,
        ' FO4 the LooksMenu path. No blocking gate — the editor is game-aware.
        If _renderHost.LastRenderedState Is Nothing Then Return
        Dim raceFormID = _renderHost.LastRenderedState.RaceFormID
        If raceFormID = 0UI Then
            MessageBox.Show(Me, "This NPC has no resolved RACE — Edit Face needs the RACE record to populate" &
                            " palette / morph / region pickers.", "Edit Face", MessageBoxButtons.OK, MessageBoxIcon.Information)
            Return
        End If
        Dim raceRec = _pluginManager.GetRecord(raceFormID)
        If raceRec Is Nothing OrElse raceRec.Header.Signature <> "RACE" Then Return
        Dim race = _ctx.ParseRaceCanonCached(raceRec)
        If race Is Nothing Then Return

        ' Capture the raw NPC's AcbsFlags so the Edit Face form can compute the original bit and
        ' the form's Cancel rollback can restore it (the overlay only stores Boolean? — the raw
        ' value lives on the NPC record).
        Dim modelNpcFormID = If(_renderHost.LastRenderedState.ModelSourceFormID <> 0UI, _renderHost.LastRenderedState.ModelSourceFormID, _renderHost.LastRenderedState.FormID)
        Dim rawNpc = _ctx.GetParsedNpc(modelNpcFormID)
        Dim rawAcbsFlags As UInteger = If(rawNpc IsNot Nothing, rawNpc.Record.ConfigurationFlags, 0UI)

        Dim formatRef As Func(Of UInteger, String) = AddressOf DescribeFormID
        Dim mainGore As Boolean = CheckBoxRenderGore.Checked

        Using dlg As New EditFace_Form(_renderHost.LastRenderedState.RootNpcFormID,
                                       _appliedPresets,
                                       _pluginManager,
                                       race,
                                       raceFormID,
                                       _renderHost.LastRenderedState.IsFemale,
                                       formatRef,
                                       rawAcbsFlags,
                                       Me,
                                       mainGore)
            dlg.ShowDialog(Me)
            ' Phase D: reload MainForm preview only when the user committed via OK. Cancel
            ' already rolled back the overlay; the MainForm preview was untouched during the
            ' modal so it's already correct.
            If dlg.DialogResult = DialogResult.OK AndAlso dlg.HasUncommittedChanges Then
                ' ⛔ LA PUERTA: lo que el editor dejo en el overlay puede haber cambiado una categoria que este
                ' NPC HEREDA; si asi fue, se lo desprende. Compara contra el overlay PRE-DIALOGO, que es el
                ' mismo clon que usa el rollback de Cancel.
                Dim falloEditor = AutorearOverlay(_renderHost.LastRenderedState.RootNpcFormID,
                                                  NpcRecordOverlay.OverlayDeAutoria(_renderHost.LastRenderedState.RootNpcFormID, _appliedPresets),
                                                  dlg.OverlayPrevio)
                If falloEditor IsNot Nothing Then
                    MessageBox.Show(Me, falloEditor, "Changes not applied", MessageBoxButtons.OK, MessageBoxIcon.Warning)
                End If
                MarkNpcDirty(_renderHost.LastRenderedState.RootNpcFormID, _renderHost)
                Try
                    Await RenderInHostAsync(_renderHost, _renderHost.LastRenderedState.RootNpcFormID)
                Catch ex As Exception
                    Logger.LogLazy(Function() $"[EDITOR] post-edit MainForm re-render failed: {ex.GetType().Name}: {ex.Message}")
                End Try
            End If
        End Using

        UpdatePasteLookEnabled()
    End Sub

    ''' <summary>Abre el diálogo CharGen Options (tamaño de textura por canal + formato del diffuse,
    ''' persistido en Config_App). El bake lee esos settings via FaceGenBuilder.OutputSettings.</summary>
    Private Sub ButtonCharGenOptions_Click(sender As Object, e As EventArgs) Handles ButtonCharGenOptions.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonCharGenOptions_Click")
        Using f As New CharGenOptionsForm()
            If f.ShowDialog(Me) = DialogResult.OK Then
                ' Las convenciones FaceTint (tab "FaceTint Conventions") afectan el composite del render
                ' EN VIVO, no sólo el bake. Re-render el NPC actual para reflejarlo.
                ' RenderFromCurrentSelection re-corre la pipeline facetint completa.
                RenderFromCurrentSelection()
            End If
        End Using
    End Sub

    Private Async Sub ButtonBuildCharGen_Click(sender As Object, e As EventArgs) Handles ButtonBuildCharGen.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonBuildCharGen_Click")
        ' Game-aware: geometry morph is game-aware (FaceGenBuildPipeline); SSE texture/facetint is handled by
        ' the SSE bake path. No blocking gate.
        ' Multi-selection → batch build with a determinate progress dialog. Otherwise the single
        ' currently-rendered NPC, reported via a blocking message box (unchanged behaviour).
        If _selectedNpcFormIDs.Count >= 2 Then
            Await BuildCharGenForSelectionAsync(_selectedNpcFormIDs.ToList())
            Return
        End If
        If _renderHost.LastRenderedState Is Nothing Then Return
        Dim modelNpcFormID = If(_renderHost.LastRenderedState.ModelSourceFormID <> 0UI,
                                _renderHost.LastRenderedState.ModelSourceFormID,
                                _renderHost.LastRenderedState.FormID)
        Await BuildCharGenSingle(modelNpcFormID)
    End Sub

    ''' <summary>Build CharGen (loose) for a single NPC, reporting via a blocking message box.</summary>
    Private Async Function BuildCharGenSingle(npcFormID As UInteger) As Task
        If npcFormID = 0UI Then Return
        Dim result As FaceGenBuilder.BuildResult
        Try
            ' willBePacked:=False — loose output stays standalone (no BA2 repack/rename), so the NIF
            ' must embed the actual on-disk texture suffix (carries _2 in DebugMode). See BuildCharGen.
            ' WriteGPUSandboxOutput corre el GL (para el _2b) -> sync en el hilo UI (contexto GL),
            ' INDEPENDIENTE de DebugMode. Sin ese flag (output CPU-only, sin GL) -> bake en thread de fondo.
            Dim fidL = npcFormID
            ' ⛔ RONDA 20b (D2): la lectura se arma ACA, en el hilo de UI, antes del Task.Run.
            Dim lecturaL = LecturaDeHorneado()
            If FaceGenBuilder.WriteGPUSandboxOutput Then
                result = FaceGenBuilder.BuildCharGen(fidL, _pluginManager, _resHeadParts, lecturaL, _appliedPresets, _renderHost, AddressOf _materialResolver.ApplyShapeMaterialOverrides, willBePacked:=False, lmSkinTemplateResolver:=AddressOf ResolveLmSkinTemplate)
            Else
                result = Await Task.Run(Function() FaceGenBuilder.BuildCharGen(fidL, _pluginManager, _resHeadParts, lecturaL, _appliedPresets, _renderHost, AddressOf _materialResolver.ApplyShapeMaterialOverrides, willBePacked:=False, lmSkinTemplateResolver:=AddressOf ResolveLmSkinTemplate))
            End If
        Catch ex As Exception
            Logger.LogLazy(Function() $"[BUILDCHARGEN] EXCEPTION {ex.GetType().Name}: {ex.Message}{vbCrLf}{ex.StackTrace}")
            result = New FaceGenBuilder.BuildResult With {.Success = False, .Summary = $"Build CharGen failed: {ex.GetType().Name}: {ex.Message}"}
        End Try

        Dim icon As MessageBoxIcon
        Dim message As String
        If result.Skipped Then
            icon = MessageBoxIcon.Information
            message = result.Summary   ' "No FaceGen head parts for this NPC — skipped."
        ElseIf result.Success AndAlso result.TextureSlotsFailed > 0 Then
            ' Success=True NO significa "salio bien": el NIF se escribio, pero un slot de TEXTURA pudo
            ' fallar y eso viaja aparte, en TextureSlotsFailed. Decir "Generated OK" con texturas caidas es
            ' el mismo agujero de observabilidad que ya documenta BakeAllRunner (un barrido reporto
            ' "4460 baked / 0 failed" habiendo escrito CERO facetint). El camino de Save ya lo mira; este no.
            icon = MessageBoxIcon.Warning
            message = $"Generated, BUT {result.TextureSlotsFailed} face texture(s) FAILED:" & vbCrLf & vbCrLf &
                      result.TextureFailureDetail & vbCrLf & vbCrLf &
                      "The NIF was written; those texture slot(s) were NOT."
        ElseIf result.Success Then
            icon = MessageBoxIcon.Information
            message = "Generated OK"
        Else
            icon = MessageBoxIcon.Error
            message = $"Error: {result.Summary}"
        End If
        MessageBox.Show(Me, message, "Build CharGen", MessageBoxButtons.OK, icon)
    End Function

    ''' <summary>Build CharGen (loose) for many NPCs with a determinate, MODAL progress dialog. The
    ''' GL-bound bake (FaceGenBuilder.BuildCharGen) MUST run on the UI thread (it owns the OpenGL
    ''' context), so it runs synchronously per NPC; <c>Await Task.Yield()</c> between NPCs returns to
    ''' the dialog's modal message loop so the bar repaints and Cancel stays responsive — the same
    ''' GL-sync / rest-async split the Save pipeline uses. The loop runs inside the dialog's Shown
    ''' event (ShowDialog), so modality blocks the main window automatically (no manual Enable toggle,
    ''' which left the owned non-modal dialog unable to repaint its Cancel button). No BA2 pack.</summary>
    Private Function BuildCharGenForSelectionAsync(formIDs As List(Of UInteger)) As Task
        If formIDs Is Nothing OrElse formIDs.Count = 0 Then Return Task.CompletedTask
        Dim total = formIDs.Count
        Dim ok As Integer = 0
        Dim skipped As Integer = 0
        Dim failed As New List(Of String)
        Dim texWarn As New List(Of String)   ' NIF escrito pero algun slot de TEXTURA fallo (Success sigue True)

        Using prog As New BuildProgress_Form()
            prog.Text = $"Build CharGen (loose) — {total} NPCs"
            prog.WorkAsync =
                Async Function(p As BuildProgress_Form) As Task
                    ' Let the dialog fully paint (Cancel button included) before the first blocking
                    ' bake. Task.Delay (NOT Task.Yield) is deliberate: a Yield continuation outranks
                    ' WM_PAINT, so the form never repaints between the synchronous GL bakes (the
                    ' "white Cancel button / frozen UI" symptom). A 1 ms delay gives the message loop
                    ' idle time to process WM_PAINT + the Cancel click before resuming.
                    Await Task.Delay(1)
                    ' Cache de decode a nivel BATCH: las texturas source (face d/_n/_s) + tint + swap se
                    ' repiten entre clones -> decode UNA vez por DDS en todo el batch (no por clon). Se limpia
                    ' en el Finally (incluso si se cancela). Equivalente CPU del TintGpuCache persistente del GL.
                    ' Techo del cache de decode: se resuelve al ABRIR el lote (ver
                    ' FaceTintCpuCompositor.BeginBatchDecodeCacheConMotivo). Antes este camino —el batch
                    ' de la GUI, por donde pasa casi todo el mundo— abria el lote sin leer
                    ' FGBAKE_DECODE_CACHE_MB, asi que la variable con la que un usuario acota la memoria
                    ' no la miraba nadie.
                    ' Y SE DICE CUAL APLICO. Descartar el motivo dejaba al usuario de la GUI —que es por
                    ' donde pasa casi todo el mundo— sin forma de saber si su FGBAKE_DECODE_CACHE_MB se leyó
                    ' o si corrió sin techo. Un techo que no se ve no se puede diagnosticar.
                    ' LA LLAMADA VA AFUERA DEL LogLazy. `LogLazy` NO evalúa el lambda si el logger está
                    ' apagado ⇒ meterla adentro dejaba el lote SIN ABRIR en el caso normal. Nunca poner un
                    ' efecto adentro de un log perezoso.
                    ' EL Begin VA PEGADO AL Try. Dejar el LogLazy en el medio es el mismo defecto que
                    ' BakeAllRunner documenta y arregla: si el log tira, el Finally con EndBatchDecodeCache
                    ' no corre y los DOS niveles del cache (DecodedTex + Single() de 4K) quedan retenidos
                    ' toda la sesion de la GUI.
                    Dim motivoCache = FaceTintCpuCompositor.BeginBatchDecodeCacheConMotivo()
                    Try
                        Logger.LogLazy(Function() $"[CHARGEN] decode cache: {motivoCache}")
                        For i = 0 To total - 1
                            If p.Cancelled Then Exit For
                            Dim fid = formIDs(i)
                            Dim npc As NPC_Data = Nothing
                            Dim name = If(_ctx.NpcCache.TryGetValue(fid, npc) AndAlso npc IsNot Nothing, TextoDeNpc(npc), fid.ToString("X8"))
                            p.SetProgress(i, total, $"Building {i + 1}/{total}: {name}")
                            Await Task.Delay(1)   ' idle window so the bar/button repaint + Cancel processes
                            If p.Cancelled Then Exit For
                            Try
                                ' WriteGPUSandboxOutput corre el GL (para el _2b) -> sync en el hilo UI (contexto
                                ' GL), INDEPENDIENTE de DebugMode. Sin ese flag (output CPU-only, sin GL) -> bake
                                ' en thread de fondo (Await Task.Run): la UI repinta y Cancel responde DURANTE el
                                ' bake. Secuencial (await uno a la vez) -> sin race.
                                Dim fidL = fid
                                ' ⛔ RONDA 20b (D2): la lectura se arma ACA, en el hilo de UI, antes del Task.Run.
                                Dim lecturaL = LecturaDeHorneado()
                                Dim r As FaceGenBuilder.BuildResult
                                If FaceGenBuilder.WriteGPUSandboxOutput Then
                                    r = FaceGenBuilder.BuildCharGen(fidL, _pluginManager, _resHeadParts, lecturaL, _appliedPresets, _renderHost, AddressOf _materialResolver.ApplyShapeMaterialOverrides, willBePacked:=False, lmSkinTemplateResolver:=AddressOf ResolveLmSkinTemplate)
                                Else
                                    r = Await Task.Run(Function() FaceGenBuilder.BuildCharGen(fidL, _pluginManager, _resHeadParts, lecturaL, _appliedPresets, _renderHost, AddressOf _materialResolver.ApplyShapeMaterialOverrides, willBePacked:=False, lmSkinTemplateResolver:=AddressOf ResolveLmSkinTemplate))
                                End If
                                If r.Skipped Then
                                    skipped += 1
                                ElseIf r.Success Then
                                    ok += 1
                                    ' Success=True con texturas caidas NO es exito: el NIF salio, el slot de
                                    ' textura no. Va a la lista de avisos (no a `failed`, que cuenta NPCs sin
                                    ' NIF) para que el resumen no diga "Built N/N" tapando el fallo.
                                    If r.TextureSlotsFailed > 0 Then
                                        texWarn.Add($"{name}: {r.TextureSlotsFailed} texture(s) FAILED — {r.TextureFailureDetail}")
                                    End If
                                Else
                                    failed.Add($"{name}: {r.Summary}")
                                End If
                            Catch ex As Exception
                                Logger.LogLazy(Function() $"[BUILDCHARGEN-BATCH] EXCEPTION 0x{fid:X8} {ex.GetType().Name}: {ex.Message}")
                                failed.Add($"{name}: {ex.Message}")
                            End Try
                        Next
                    Finally
                        FaceTintCpuCompositor.EndBatchDecodeCache()
                    End Try
                    p.SetProgress(total, total, "Done.")
                End Function
            prog.ShowDialog(Me)   ' modal: runs WorkAsync on Shown, closes itself when the loop ends
        End Using

        Dim doneCount = ok + skipped + failed.Count
        Dim summary = $"Built CharGen (loose) for {ok}/{total} NPC(s)."
        If skipped > 0 Then summary &= $"{vbCrLf}Skipped {skipped} (no FaceGen head parts)."
        If doneCount < total Then summary &= $"{vbCrLf}Cancelled — {total - doneCount} not processed."
        If failed.Count > 0 Then
            Dim shown = failed.Take(15).ToList()
            summary &= $"{vbCrLf}{vbCrLf}Failed ({failed.Count}):{vbCrLf}" & String.Join(vbCrLf, shown)
            If failed.Count > shown.Count Then summary &= $"{vbCrLf}… (+{failed.Count - shown.Count} more)"
        End If
        If texWarn.Count > 0 Then
            Dim shownT = texWarn.Take(15).ToList()
            summary &= $"{vbCrLf}{vbCrLf}⚠ {texWarn.Count} NPC(s) got their NIF but FAILED a face texture:{vbCrLf}" & String.Join(vbCrLf, shownT)
            If texWarn.Count > shownT.Count Then summary &= $"{vbCrLf}… (+{texWarn.Count - shownT.Count} more)"
        End If
        MessageBox.Show(Me, summary, "Build CharGen", MessageBoxButtons.OK,
                        If(failed.Count = 0 AndAlso texWarn.Count = 0, MessageBoxIcon.Information, MessageBoxIcon.Warning))
        Return Task.CompletedTask
    End Function

    ''' <summary>Re-trigger the on-demand NPC load for the currently-rendered NPC. Same path
    ''' LooksMenu Paste uses; reconstructs every render-side cache (geometry, materials,
    ''' tints) from records + overlay. Used when geometry-affecting edits happen, or as a
    ''' fallback when an in-place refresh can't guarantee correctness.</summary>
    Private Sub ReloadCurrentNpcFull()
        If _renderHost.LastRenderedState Is Nothing Then
            Return
        End If
        Dim modelFormID = If(_renderHost.LastRenderedState.ModelSourceFormID <> 0UI, _renderHost.LastRenderedState.ModelSourceFormID, _renderHost.LastRenderedState.FormID)
        Dim raw = _ctx.GetParsedNpc(modelFormID)
        If raw Is Nothing Then
            Return
        End If
        Dim version = Threading.Interlocked.Increment(_previewRequestVersion)
        ' Fire-and-forget but with explicit exception trap. A silently-swallowed exception in
        ' the async chain is the most likely culprit when the main render goes black after a
        ' HeadParts edit (the renderer ran Model.Clean and then never finished Setup_GL because
        ' something downstream threw). Logging here surfaces the cause.
        Dim t = LoadNPCOnDemandAsyncFromExisting(raw, version)
        t.ContinueWith(Sub(failedTask)
                           Try
                               Dim ex = failedTask.Exception
                               Dim st = ex?.GetBaseException()?.StackTrace
                               Logger.LogLazy(Function() $"[RELOAD] faulted: {ex?.GetBaseException()?.GetType().Name}: {ex?.GetBaseException()?.Message}{Environment.NewLine}{st}")
                           Catch
                           End Try
                       End Sub, Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted)
    End Sub

    Private Sub ButtonCopyLook_Click(sender As Object, e As EventArgs) Handles ButtonCopyLook.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonCopyLook_Click")
        If _renderHost.CurrentBaseState Is Nothing Then Return
        Dim built = BuildPresetFromState(_renderHost.CurrentBaseState)
        If built Is Nothing Then
            MessageBox.Show("Could not capture the current NPC state.", "Copy Look",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If
        _clipboardPreset = built
        _clipboardSourceRaceFormID = _renderHost.CurrentBaseState.RaceFormID
        UpdatePasteLookEnabled()

        Dim consoleCmd = $"player.placeatme {_renderHost.CurrentBaseState.RootNpcFormID:X8} 1"
        Try
            Clipboard.SetText(consoleCmd)
        Catch ex As Exception
        End Try

    End Sub

    Private Async Sub ButtonPasteLook_Click(sender As Object, e As EventArgs) Handles ButtonPasteLook.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonPasteLook_Click")
        ' Double-check — the button should already be disabled when this isn't true (the enable
        ' state is recomputed on every NPC selection and on Copy), but the click handler must
        ' refuse anyway in case anything bypasses the gating.
        If Not IsClipboardCompatibleWithCurrentNpc() Then Return

        Dim npcFormID = _renderHost.CurrentBaseState.RootNpcFormID
        Dim npc As NPC_Data = Nothing
        If Not _ctx.NpcCache.TryGetValue(npcFormID, npc) OrElse npc Is Nothing Then
            MessageBox.Show("Could not find NPC record in cache.", "Paste Look",
                            MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return
        End If

        ' Ask the user which categories of the clipboard preset to actually apply. Cancel = no-op,
        ' nothing changes on the target NPC. The dialog defaults all checkboxes to True so the
        ' "select OK without thinking" path matches the legacy "paste everything" behavior; the copied
        ' preset is handed in so each row can show how much it actually carries.
        Dim isSseGame = (Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim)
        Dim options As PresetCategories.PresetCategoryOptions
        Using dlg As New PasteOptionsDialog(isSseGame, _clipboardPreset)
            If dlg.ShowDialog(Me) <> DialogResult.OK Then Return
            options = dlg.BuildOptions()
        End Using

        ' The target's live overlay serves twice: as the preserve BASELINE for the unticked categories
        ' (what the NPC shows RIGHT NOW, editor work included, falling back to the raw record where the
        ' overlay has nothing), and as the rollback value if the render throws.
        Dim previousOverlay = NpcRecordOverlay.OverlayDeAutoria(npcFormID, _appliedPresets)
        Dim filtered = ArmarPresetDePegado(npcFormID, npc, _clipboardPreset, previousOverlay, options, isSseGame)
        ' ⛔ Misma puerta que el Load: pegar una categoria heredable sobre un heredero lo desprende.
        Dim deshacerPegar As Action = Nothing
        Dim desprendioPegar As Boolean = False
        Dim falloPegar = AutorearOverlay(npcFormID, filtered, previousOverlay, desprendioPegar, deshacerPegar)
        If falloPegar IsNot Nothing Then
            MessageBox.Show(Me, falloPegar, "Paste not applied", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If

        Try
            Dim requestVersion = Interlocked.Increment(_previewRequestVersion)
            Await LoadNPCOnDemandAsyncFromExisting(npc, requestVersion)
            MarkNpcDirty(npcFormID, _renderHost)
        Catch ex As Exception
            ' ⛔ El rollback tiene que deshacer TODO, no solo el overlay. Este `Catch` declara que quiere dejar
            ' al NPC como estaba, y desde que existe la puerta «como estaba» incluye NO estar desprendido:
            ' restaurar el overlay y dejar el bit bajado con el bucket del terminal copiado seria un MEDIO
            ' ESTADO. Los dos Load NO llaman a esto a proposito: ahi el usuario dio OK y el desprendimiento SE
            ' QUIERE conservar -- su `Catch` solo cubre el re-render, que es cosmetico.
            If deshacerPegar IsNot Nothing Then
                deshacerPegar()
            ElseIf previousOverlay Is Nothing Then
                _appliedPresets.Remove(npcFormID)
            Else
                _appliedPresets(npcFormID) = previousOverlay
            End If
            MessageBox.Show($"Failed to render pasted look: {ex.Message}{vbCrLf}Overlay reverted.",
                            "Paste Look", MessageBoxButtons.OK, MessageBoxIcon.Error)
        End Try
    End Sub

    ''' <summary>⛔⛔ RONDA 14 (rev-35, DECISIONES 15b): el preset que Paste Look autorea sobre el NPC DESTINO. El
    ''' portapapeles lo armo Copy (`BuildPresetFromState`) con el sexo del ORIGEN: su bundle de plantilla de piel LM trae la
    ''' cabeza/headRear de ESE sexo. Al pegar, la plantilla de piel se resuelve con el sexo EFECTIVO del DESTINO por la
    ''' MISMA sede que el Load (<see cref="AjustarPresetAlSexoDelDestino"/>, sexo de <see cref="SexoEfectivoDeLaSesion"/>).
    ''' Friend: el testigo (EstadoAbGate G18 R14-rev35) llama esta misma funcion, que es la que usa el click.
    ''' <para>⛔⛔ RONDA 15 (DECISIONES 15b REFINADO, 15-sep): el Paste NO VALIDA LAS CAPAS DE TINTE. La validacion por
    ''' raza/sexo es el `LoadPreset` del motor (f4ee CharGenInterface.cpp:512-527) y corre cuando entra un ARCHIVO; el
    ''' Paste es una copia INTERNA entre dos NPC de la sesion, cuyas capas ya pasaron por esa puerta al entrar. Del
    ''' destino sale SOLO el sexo, y solo para la plantilla de piel LM (head/headRear). MEDIDO en la ronda 14: validar al
    ''' pegar cambiaba las capas tambien entre NPC del MISMO sexo -- el portapapeles trae `TemplateColorIndex=-1` en las
    ''' de paleta y la validacion las dejaba con el primer color de la plantilla (TETI/TEND distintos al guardar).</para></summary>
    Friend Function ArmarPresetDePegado(npcFormID As UInteger, npc As NPC_Data,
                                        portapapeles As LooksmenuLoader.LooksmenuPreset,
                                        previousOverlay As LooksmenuLoader.LooksmenuPreset,
                                        options As PresetCategories.PresetCategoryOptions,
                                        isSseGame As Boolean) As LooksmenuLoader.LooksmenuPreset
        ' ⛔ Mismo motivo que el Load: `targetRaw` EFECTIVO. Ver `RecordEfectivoParaAutoria`.
        Dim filtered = PresetCategoryFilter.BuildFiltered(portapapeles,
                                                          RecordEfectivoParaAutoria(npcFormID, npc),
                                                          previousOverlay, options, isSseGame,
                                                          ResolveHdptForOrphanCascade(), AddressOf ResolveLmSkinTemplate)
        ' Con el portapapeles, la inyeccion rastreada del bundle es la que hizo Copy con el sexo del origen: la de OTRO
        ' sexo que el destino se retira antes de materializar la del destino.
        ' ⛔ RONDA 15: `validarTintes:=False` -- ver el resumen de arriba. Las capas del portapapeles viajan TAL CUAL.
        ' ⛔ RONDA 19: la firma pide el contexto (la raza efectiva de la validacion). El pegado no valida, pero el contexto
        ' es el MISMO que ya armaba para el sexo: uno por click, como antes.
        Dim ctxDePegado = NuevoContextoDeGuardado()
        AjustarPresetAlSexoDelDestino(npcFormID, npc, portapapeles, filtered, options, isSseGame,
                                      SexoEfectivoDeLaSesion(npc, ctxDePegado), ctxDePegado, retirarInyeccionDeOtroSexo:=True,
                                      validarTintes:=False)
        Return filtered
    End Function

    ''' <summary>⛔⛔ UNA sede para Load LooksMenu y Paste Look (RONDA 14, rev-35): con el sexo EFECTIVO del NPC destino
    ''' <paramref name="sexoEfectivoFemale"/> (el llamador lo saca de <see cref="SexoEfectivoDeLaSesion"/>),
    ''' <list type="bullet">
    ''' <item>materializa la cabeza/headRear de la plantilla de piel LM en <c>HeadPartFormIDs</c>
    ''' (<see cref="NpcRecordOverlay.MaterializeLmTemplateBundleToPreset"/>). El bundle elige cara/cabeza por sexo
    ''' (SkinInterface.cpp:292-320) y pregunta por el sexo del ACTOR — la base viva, que para un heredero trae el 0x1
    ''' FUSIONADO de la plantilla (FO4 0x1406582C5);</item>
    ''' <item>con <paramref name="validarTintes"/>, valida las capas de tinte contra la plantilla de tintes de la raza
    ''' por sexo (CharGenInterface.cpp:512-527, <see cref="NpcRecordOverlay.ValidarTintsDelArchivo"/>), solo cuando la
    ''' categoria Tints viene de <paramref name="source"/>.</item>
    ''' </list>
    ''' <paramref name="retirarInyeccionDeOtroSexo"/>: solo Paste (la inyeccion rastreada del portapapeles es la de Copy
    ''' con el sexo del origen). El Load no la retira: las head parts del archivo son del archivo.
    ''' <para><paramref name="validarTintes"/>: solo el Load (RONDA 15, DECISIONES 15b REFINADO). La validacion es el
    ''' `LoadPreset` del motor y corre cuando entra un ARCHIVO; el Paste copia estado interno que ya paso por esa puerta.</para></summary>
    Private Sub AjustarPresetAlSexoDelDestino(npcFormID As UInteger, npc As NPC_Data,
                                              source As LooksmenuLoader.LooksmenuPreset,
                                              toApply As LooksmenuLoader.LooksmenuPreset,
                                              options As PresetCategories.PresetCategoryOptions,
                                              isSseGame As Boolean,
                                              sexoEfectivoFemale As Boolean,
                                              ctx As NpcOverrideSaver.SaveContext,
                                              retirarInyeccionDeOtroSexo As Boolean,
                                              validarTintes As Boolean)
        If retirarInyeccionDeOtroSexo Then
            NpcRecordOverlay.RetirarInyeccionLmDeOtroSexo(toApply, sexoEfectivoFemale, AddressOf ResolveLmSkinTemplate)
        End If
        ' WYSIWYG: if the preset references an LM SkinTemplate, materialize its head/
        ' headRear HDPT swaps into preset.HeadPartFormIDs so Save ESP / Edit Face / Copy see
        ' the same picture the live render shows via ApplyPresetOverlayToNpcData. The template
        ' bundle is otherwise applied only to the runtime shadow; without this call the JSON
        ' could be loaded, the preview would render the template HDPTs, but exporting to ESP
        ' would emit raw NPC PNAM (no headRear swap).
        NpcRecordOverlay.MaterializeLmTemplateBundleToPreset(toApply, sexoEfectivoFemale,
                                                 AddressOf ResolveLmSkinTemplate,
                                                 RecordEfectivoParaAutoria(npcFormID, npc))
        ' El ColorID de cada capa de paleta NO se re-deriva del Color: el motor lo VALIDA contra la raza
        ' (f4ee CharGenInterface.cpp:512-527 — índice sin plantilla ⇒ capa salteada; ColorID sin match ⇒ el
        ' primer color de la plantilla). La ley vive en NpcRecordOverlay.ValidarCapasDeTinteContraLaRaza y se
        ' aplica ACÁ, una sola vez, al preset que queda en _appliedPresets: el overlay, Edit Face, el informe
        ' de compatibilidad y Copy ven el estado del motor y no el JSON crudo. SÓLO cuando las capas vienen
        ' del SOURCE (misma condición con la que BuildFiltered las toma del source): con la categoría sin
        ' tickear o con el bloque Tints que lanzó, BuildFiltered las sembró del baseline (ya validado al
        ' cargarse) o del record, y las del record no pasan por LoadPreset en el motor — validarlas las
        ' salteaba o les pisaba el ColorID.
        ' ⛔⛔ RONDA 19 (rev-55, DECISION del usuario: cambia bytes): la raza es la EFECTIVA de la base viva, por la sede del
        ' guardado (`NpcOverrideSaver.RazaEfectivaParaGuardado`, proyeccion de la fuente de Traits con `ctx`). Aca decia que
        ' `npc` es el raw cacheado «con la raza vieja tras un cambio de raza en el editor» y por eso leia el override: FALSO.
        ' El editor escribe la raza nueva sobre la instancia CACHEADA y el override a la vez (NpcEditor_Form :1483/:1567) y
        ' editar la raza desprende Traits (:1261/:1303), asi que la cache ya trae la raza nueva — testigo EstadoAbGate --g18
        ' R19-C4. Lo que SI estaba mal es el heredero: su raza CRUDA no es la que el bit 0 le deja, y la plantilla de tintes
        ' salia de la raza equivocada (FO4: 187 herederos con plantilla distinta). Sin `??` con el override.
        ' ⛔ RONDA 15: y SOLO en el Load (`validarTintes`). Ver el parametro.
        If validarTintes AndAlso Not isSseGame AndAlso options.FaceTints AndAlso
           PresetCategoryFilter.MotorEscribe(source, PresetCategory.FaceTints, isSseGame) Then
            Dim raceFidForTints As UInteger = NpcOverrideSaver.RazaEfectivaParaGuardado(npc, ctx)
            Dim raceForTints As Canon.IRace = Nothing
            Dim raceRecForTints = _pluginManager.GetRecord(raceFidForTints)
            If raceRecForTints IsNot Nothing AndAlso raceRecForTints.Header.Signature = "RACE" Then
                raceForTints = _ctx.ParseRaceCanonCached(raceRecForTints)
            End If
            NpcRecordOverlay.ValidarTintsDelArchivo(toApply, raceForTints, sexoEfectivoFemale, _pluginManager, npcFormID)
        End If
    End Sub

    ''' <summary>Capture the current rendered state into a LooksMenu preset and save it to a JSON
    ''' file. Default location is Data\F4SE\Plugins\F4EE\Presets\ — the same folder
    ''' Load LooksMenu reads from. Default filename is the NPC's EditorID.</summary>
    Private Sub ButtonSaveLooksmenu_Click(sender As Object, e As EventArgs) Handles ButtonSaveLooksmenu.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonSaveLooksmenu_Click")
        ' LooksMenu presets are the FO4 f4ee format (F4SE\Plugins\F4EE). SSE writes a RaceMenu (.jslot):
        ' capture the same preset the FO4 path does (BuildPresetFromState now carries the SSE fields), map
        ' it to a jslot via RaceMenuPresetMapper.ToJslot, and write it under Data\SKSE\Plugins\CharGen\Presets.
        If Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then
            SaveRaceMenuPresetForSse()
            Return
        End If
        If _renderHost.CurrentBaseState Is Nothing Then Return

        Dim npcFormID = _renderHost.CurrentBaseState.RootNpcFormID
        Dim npc As NPC_Data = Nothing
        If Not _ctx.NpcCache.TryGetValue(npcFormID, npc) OrElse npc Is Nothing Then
            MessageBox.Show("Could not find NPC record in cache.", "Save LooksMenu",
                            MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return
        End If

        Dim preset = BuildPresetFromState(_renderHost.CurrentBaseState)
        If preset Is Nothing Then
            MessageBox.Show("Could not capture the current NPC state.", "Save LooksMenu",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If

        Dim defaultDir = IO.Path.Combine(_dataPath, "F4SE", "Plugins", "F4EE", "Presets")
        Try
            If Not IO.Directory.Exists(defaultDir) Then IO.Directory.CreateDirectory(defaultDir)
        Catch
            ' Fall back to the data root if we can't create the default folder.
            defaultDir = _dataPath
        End Try

        Dim defaultName = If(String.IsNullOrEmpty(npc.EditorID), $"NPC_{npc.FormID:X8}", npc.EditorID) & ".json"

        Using dlg As New SaveFileDialog()
            dlg.Title = "Save LooksMenu Preset"
            dlg.Filter = "LooksMenu preset (*.json)|*.json"
            dlg.InitialDirectory = defaultDir
            dlg.FileName = defaultName
            dlg.OverwritePrompt = True
            dlg.AddExtension = True
            dlg.DefaultExt = "json"
            If dlg.ShowDialog(Me) <> DialogResult.OK Then Return

            Try
                ' Los campos que no se pudieron nombrar quedan FUERA del preset a propósito (preservar es más
                ' seguro que borrar), pero eso tiene que decirse: si no, el usuario guarda creyendo que el
                ' outfit/piel viajó. El caso típico es un record recién creado que todavía no se guardó al ESP.
                Dim omitted As List(Of String) = Nothing
                Dim json = LooksmenuLoader.SerializePreset(preset, _pluginManager, omitted)
                ' ⛔ NI `WriteAllText` (CREATE_ALWAYS: ACCESS_DENIED sobre un destino OCULTO, y un
                ' archivo nuevo rompe el VFS/hardlink) NI `Escribir`: es UN archivo por click del usuario,
                ' a una ruta que el eligio, con `OverwritePrompt = True` — o sea que el destino puede ser un
                ' preset SUYO que ya existe, y el dialogo arranca DENTRO de un mod. El veredicto ya estaba
                ' escrito para el gemelo exacto en `DictionaryPicker_Control`: la red la pone `GuardarConCopia`.
                Dim jsonBytes = New System.Text.UTF8Encoding(False).GetBytes(json)
                BSA_BA2_Library_DLL.EscrituraEnElLugar.GuardarConCopia(dlg.FileName, Sub(fs) fs.Write(jsonBytes, 0, jsonBytes.Length))
                If omitted IsNot Nothing AndAlso omitted.Count > 0 Then
                    MessageBox.Show(
                        "The preset was saved, but these fields could NOT be included because the record they " &
                        "point at does not belong to any loaded plugin yet:" & vbCrLf & vbCrLf &
                        "  • " & String.Join(vbCrLf & "  • ", omitted) & vbCrLf & vbCrLf &
                        "Save the plugin (Save ESP) first and then re-save the preset if you want them in it. " &
                        "They were left out rather than written as ""none"", so loading this preset will keep " &
                        "whatever the target NPC already has instead of clearing it.",
                        "Save LooksMenu", MessageBoxButtons.OK, MessageBoxIcon.Warning)
                End If
            Catch ex As Exception
                MessageBox.Show($"Failed to write preset: {ex.Message}", "Save LooksMenu",
                                MessageBoxButtons.OK, MessageBoxIcon.Error)
            End Try
        End Using
    End Sub

    ''' <summary>SSE counterpart of <see cref="ButtonSaveLooksmenu_Click"/>: capture the current rendered
    ''' state into a preset (the FO4 <see cref="BuildPresetFromState"/> now carries SSE fields), map it to a
    ''' RaceMenu <c>.jslot</c> via <see cref="RaceMenuPresetMapper.ToJslot"/>, and write it to
    ''' Data\SKSE\Plugins\CharGen\Presets (skee64 PapyrusCharGen.cpp). Default filename is the NPC EditorID.</summary>
    Private Sub SaveRaceMenuPresetForSse()
        If _renderHost.CurrentBaseState Is Nothing Then Return

        Dim npcFormID = _renderHost.CurrentBaseState.RootNpcFormID
        Dim npc As NPC_Data = Nothing
        If Not _ctx.NpcCache.TryGetValue(npcFormID, npc) OrElse npc Is Nothing Then
            MessageBox.Show("Could not find NPC record in cache.", "Save RaceMenu",
                            MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return
        End If

        Dim preset = BuildPresetFromState(_renderHost.CurrentBaseState)
        If preset Is Nothing Then
            MessageBox.Show("Could not capture the current NPC state.", "Save RaceMenu",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If
        ' race + gender → translate each record TINI back to the .jslot POSITIONAL index (inverse of load).
        Dim jRaceFid As UInteger = If(_renderHost.CurrentBaseState IsNot Nothing, _renderHost.CurrentBaseState.RaceFormID, 0UI)
        Dim jFemale As Boolean = _renderHost.CurrentBaseState IsNot Nothing AndAlso _renderHost.CurrentBaseState.IsFemale
        Dim j = RaceMenuPresetMapper.ToJslot(preset, _pluginManager, jRaceFid, jFemale)

        ' Same _dataPath Data-root the FO4 Save uses; RaceMenu presets live under SKSE\Plugins\CharGen\Presets.
        Dim defaultDir = IO.Path.Combine(_dataPath, "SKSE", "Plugins", "CharGen", "Presets")
        Try
            If Not IO.Directory.Exists(defaultDir) Then IO.Directory.CreateDirectory(defaultDir)
        Catch
            ' Fall back to the data root if we can't create the default folder.
            defaultDir = _dataPath
        End Try

        Dim defaultName = If(String.IsNullOrEmpty(npc.EditorID), $"NPC_{npc.FormID:X8}", npc.EditorID) & ".jslot"

        Using dlg As New SaveFileDialog()
            dlg.Title = "Save RaceMenu Preset"
            dlg.Filter = "RaceMenu preset (*.jslot)|*.jslot"
            dlg.InitialDirectory = defaultDir
            dlg.FileName = defaultName
            dlg.OverwritePrompt = True
            dlg.AddExtension = True
            dlg.DefaultExt = "jslot"
            If dlg.ShowDialog(Me) <> DialogResult.OK Then Return

            Try
                ' ⛔ Misma ley que el preset de LooksMenu de arriba: archivo por click, ruta elegida por
                ' el usuario, `OverwritePrompt` prendido. `GuardarConCopia`, no `WriteAllBytes`.
                Dim jslotBytes = j.Save()
                BSA_BA2_Library_DLL.EscrituraEnElLugar.GuardarConCopia(dlg.FileName, Sub(fs) fs.Write(jslotBytes, 0, jslotBytes.Length))
            Catch ex As Exception
                MessageBox.Show($"Failed to write preset: {ex.Message}", "Save RaceMenu",
                                MessageBoxButtons.OK, MessageBoxIcon.Error)
            End Try
        End Using
    End Sub

    ''' <summary>Save the current NPC override into an auto-generated plugin (.esp/.esm).
    ''' Workflow:
    '''   1. Scan Data\ for plugins whose TES4.CNAM matches NPC_MANAGER_AUTHOR_CNAM.
    '''   2. Show SaveEsp_Form: pick existing plugin to update, or new with auto-suffix name.
    '''   3. Build NpcOverrideEntry from the current NPC's full type-safe parse.
    '''   4. Pass to SaveNpcEspWriter.SaveOverridePlugin which handles MAST cleanup
    '''      (drop unused masters, re-map FormIDs to new MAST list).
    ''' Light master flag default is taken from the source NPC's master plugin (IsESM).</summary>
    Private Async Sub ButtonSavePlugin_Click(sender As Object, e As EventArgs) Handles ButtonSavePlugin.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonSavePlugin_Click")
        ' Toolbar Save → defaults to the "All changed" scope. The tree context-menu "Save Selected"
        ' calls LaunchSaveDialogAsync(defaultToSelected:=True) instead.
        Await LaunchSaveDialogAsync(defaultToSelected:=False)
    End Sub

    ''' <summary>Open the Save ESP/ESM dialog. <paramref name="defaultToSelected"/> picks the default
    ''' scope radio: False (toolbar) → "All changed"; True (context-menu "Save Selected") → "Selected"
    ''' (the NPC multi-selection / conjunto). Both scope labels always show their NPC count.</summary>
    Private Async Function LaunchSaveDialogAsync(defaultToSelected As Boolean) As Task
        If _renderHost.CurrentBaseState Is Nothing Then Return

        ' "Selected" scope = the NPC multi-selection (the conjunto), or the currently-rendered NPC
        ' when nothing is multi-selected. Always savable, even if not dirty (forwarded/identity
        ' override). The first entry is the anchor for the existing-plugin scan + source plugin.
        Dim selectedFormIDs As New List(Of UInteger)
        If _selectedNpcFormIDs.Count >= 1 Then
            selectedFormIDs.AddRange(_selectedNpcFormIDs)
        Else
            selectedFormIDs.Add(_renderHost.CurrentBaseState.RootNpcFormID)
        End If
        Dim selectedInputs As New List(Of NpcOverrideSaver.NpcSaveInput)
        Dim seenSel As New HashSet(Of UInteger)
        For Each fid In selectedFormIDs
            Dim inp = TryBuildNpcSaveInput(fid)
            If inp IsNot Nothing AndAlso seenSel.Add(fid) Then selectedInputs.Add(inp)
        Next
        If selectedInputs.Count = 0 Then
            MessageBox.Show("Could not find or parse the selected NPC record(s).", "Save ESP/ESM",
                            MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return
        End If
        Dim selectedInput = selectedInputs(0)
        Dim selectedFormID = selectedInput.NpcFormID

        ' The "Apply to all changed NPCs" scope = every dirty NPC (parsed; unparseable ones skipped).
        Dim allDirtyInputs As New List(Of NpcOverrideSaver.NpcSaveInput)
        Dim seen As New HashSet(Of UInteger)
        For Each fid In _dirtyNpcs
            Dim inp = TryBuildNpcSaveInput(fid)
            If inp IsNot Nothing AndAlso seen.Add(fid) Then allDirtyInputs.Add(inp)
        Next
        ' If nothing is dirty, the "all" scope collapses to the selected NPC so it is never empty.
        If allDirtyInputs.Count = 0 Then allDirtyInputs.Add(selectedInput)

        ' Source plugin's IsESM (default light-master flag) — from the selected NPC's source.
        Dim sourceMasterIsEsm As Boolean = False
        For Each plugin In _pluginManager.Plugins
            If plugin Is Nothing Then Continue For
            If String.Equals(plugin.FileName, selectedInput.SourcePluginName, StringComparison.OrdinalIgnoreCase) Then
                sourceMasterIsEsm = plugin.IsESM
                Exit For
            End If
        Next

        ' Scan Data\ for existing auto-generated plugins (ContainsTargetNpc keyed to the selected NPC).
        Dim existing = ScanForAutoGeneratedPlugins(selectedFormID)

        ' Build SaveContext — bundles the dependencies the orchestrator (NpcOverrideSaver) needs
        ' to call back into the host. All MainForm helpers it consumes (overlay merge, round-trip
        ' field copy, parallel-collection sync, CharGen bake) are forwarded as delegates so the
        ' orchestrator stays UI-free.
        Dim ctx = NuevoContextoDeGuardado()

        ' Show dialog. The form runs the orchestrator internally (async, with progress in an
        ' embedded panel), and exposes the result via dlg.ExecutionResult. ShowDialog returns
        ' DialogResult.OK only after the save finished successfully.
        Dim execResult As NpcOverrideSaver.SaveExecutionResult = Nothing
        Dim target As SaveEsp_Form.SaveTarget = Nothing
        Using dlg As New SaveEsp_Form(_dataPath, existing, selectedInputs, allDirtyInputs, sourceMasterIsEsm, ctx, defaultToSelected, selectedInput.SourcePluginName)
            If dlg.ShowDialog(Me) <> DialogResult.OK Then Return
            target = dlg.Result
            execResult = dlg.ExecutionResult
        End Using
        If target Is Nothing OrElse execResult Is Nothing Then Return
        ' "EL ESP SE ESCRIBIÓ" NO ES LO MISMO QUE "EL GUARDADO SALIÓ BIEN", y pegarlos duplicaba records.
        ' El ESP es el punto de no retorno, pero DESPUÉS van el sidecar, los .ini de BodyGen y InstallPex (que
        ' lanza a propósito). Con `Not execResult.Success Then Return` cualquier excepción de esas fases se
        ' llevaba puesto el readback y, con él, PromoteSavedDrafts. Al reintentar, el OTFT/ARMO ya escrito se
        ' preserva con su FormID REAL mientras el draft en memoria sigue en 0xFF…, y `alreadyEmitted`
        ' (en NpcOverrideSaver) sólo contiene FormID reales ⇒ se emite OTRA VEZ como record nuevo, con `_2`
        ' pegado al EditorID y sin un aviso. Repetible por cada reintento, y viaja al plugin que se distribuye.
        ' Disparadores reales: Data\Scripts de sólo lectura, carpeta virtual del mod manager, juego abierto.
        ' Con `WriterResult` presente el archivo YA está en disco, así que el estado en memoria tiene que
        ' alinearse con él igual; la falla de la fase posterior se reporta aparte, no se esconde.
        Dim espWasWritten = execResult.WriterResult IsNot Nothing
        If Not execResult.Success AndAlso Not espWasWritten Then Return
        ' Falla PARCIAL (el ESP salió, una fase posterior no): el diálogo ya se lo dijo al usuario con el
        ' detalle. El box de "Saved N NPCs" del final se suprime — dos diálogos seguidos, el segundo diciendo
        ' que salió todo bien, es peor que no decir nada.
        Dim savePartiallyFailed = Not execResult.Success

        ' Drafts written this save (OTFT outfits + LVLI leveled lists) are PROMOTED to real records inside
        ' ApplyPostSaveReadback: once the saved plugin is re-mounted, every reference still pointing at a
        ' provisional FormID is remapped to the real record and the draft is dropped from the in-memory set,
        ' so re-using the outfit on another NPC reuses the real record instead of re-emitting a duplicate.

        ' Cache update (add/refresh the auto-gen plugin entry without re-scanning disk).
        If target.IsNewPlugin Then
            RegisterSavedPluginInCache(target.TargetPath, execResult.SavedFormIDs, target.MarkAsMaster, target.LightMaster)
        Else
            RefreshSavedPluginInCache(target.TargetPath, execResult.SavedFormIDs, target.MarkAsMaster, target.LightMaster)
        End If
        ' A just-saved plugin may enable Export FOMOD for the current selection without reselecting.
        UpdateExportFomodEnabled()

        ' Mark-to-delete post-save: BEFORE the readback re-mounts anything, snapshot which marked FormIDs were
        ' actually dropped from THIS save's target (their winning record is currently sourced from the target
        ' plugin) plus their CharGen bake loose paths (origin/local FormID resolve cleanly here, before Part 2
        ' reverts them). Marks pointing at a record in a DIFFERENT plugin were no-ops on disk (saver Phase 2a) and
        ' are left to the in-memory model untouched — the user re-marks before saving that plugin.
        Dim targetBaseName = IO.Path.GetFileName(target.TargetPath)
        Dim droppedFromTarget As New List(Of UInteger)
        Dim faceGenLooseToDelete As New List(Of String)
        For Each fid In _recordsToRemove
            Dim rec = _pluginManager.GetRecord(fid)
            If rec IsNot Nothing AndAlso String.Equals(rec.SourcePluginName, targetBaseName, StringComparison.OrdinalIgnoreCase) Then
                droppedFromTarget.Add(fid)
                faceGenLooseToDelete.AddRange(ResolveNpcFaceGenLoosePaths(fid))
            End If
        Next

        ' Step 6: re-read the just-saved records as the new baseline (mount the written plugin last
        ' in load order), strip the now-persisted ESP fields from each overlay (keeping non-ESP
        ' BodyMorphs/Skin), clear the dirty marks, regroup in the tree, and re-render the loaded NPC.
        Await ApplyPostSaveReadback(execResult.WrittenNpcFormIDs, target.TargetPath, execResult.DraftFormIdMap,
                                    sidecarWritten:=execResult.SidecarWritten)

        ' Part 3 — delete the removed NPCs' CharGen bake LOOSE files (NIF + _d/_msn/_s DDS, incl. debug _2 variants).
        ' Safe (disk-only). The BA2-packed bakes are left as a TODO (see DeleteFaceGenLooseFiles remarks).
        DeleteFaceGenLooseFiles(faceGenLooseToDelete)

        ' Part 2 — make the dropped records DISAPPEAR from the in-memory model (they were preserved by an earlier
        ' in-session mount, so the readback's re-mount can't remove them). Revert each (NEW app record → drop;
        ' OVERRIDE → restore the base), fix _allNPCs, then rebuild the tree model + repopulate so the node vanishes
        ' (NEW) or reappears under the base plugin group (OVERRIDE).
        QuitarDelModeloLosRecordsCaidos(droppedFromTarget)

        ' Removal intents were applied by the saver's Phase 2a (it dropped every target-plugin record whose GLOBAL
        ' FormID is in this set). Clear it now so a stale mark can't re-drop a record the user later re-authors: e.g.
        ' revert-then-re-edit-then-save re-emits the override in Phase 2e/2f this save, but an uncleared mark would
        ' make the NEXT save's Phase 2a delete the freshly-written record again. Fids that pointed at a record in a
        ' DIFFERENT plugin were no-ops here and are dropped too — the user re-marks before saving that plugin.
        _recordsToRemove.Clear()

        Dim savedCount = execResult.WrittenNpcFormIDs.Count
        Dim what = If(savedCount = 1, $"{If(selectedInput.Npc?.EditorID, selectedFormID.ToString("X8"))}", $"{savedCount} NPCs")
        ' Title reflects the icon: a texture/pack warning (VerifierIcon = Warning) says so up front instead of
        ' a bare "Save ESP/ESM" over a body that quietly reports missing textures.
        Dim boxTitle = If(execResult.VerifierIcon = MessageBoxIcon.Warning,
                          "Save ESP/ESM — completed with warnings", "Save ESP/ESM")
        ' En una falla PARCIAL el diálogo de Save ya mostró el detalle de qué fase reventó. Sacar acá un
        ' "Saved N NPCs" liso sería contradecirlo con el último diálogo que ve el usuario, que es el que se
        ' recuerda.
        ' Lo que el EMISOR encontró y el usuario tiene que ver: hoy, los textos localizados que no se
        ' pudieron resolver contra las tablas de idioma y salieron VACÍOS. El archivo sale bien formado y
        ' el NPC sin nombre, así que sin esto la pérdida es invisible — y como el aviso cambia el
        ' veredicto, también cambia el ícono y el título.
        Dim avisosDelEmisor = If(execResult.WriterResult?.Advertencias, New List(Of String)())
        Dim resumenAvisos As String = ""
        If avisosDelEmisor.Count > 0 Then
            Const TOPE = 10
            resumenAvisos = Environment.NewLine & Environment.NewLine &
                            $"{avisosDelEmisor.Count} text field(s) could not be resolved against the language " &
                            "tables and were written EMPTY:" & Environment.NewLine &
                            String.Join(Environment.NewLine, avisosDelEmisor.Take(TOPE).Select(Function(a) "  · " & a))
            If avisosDelEmisor.Count > TOPE Then
                resumenAvisos &= Environment.NewLine & $"  … and {avisosDelEmisor.Count - TOPE} more."
            End If
            boxTitle = "Save ESP/ESM — completed with warnings"
        End If
        Dim iconoFinal = If(avisosDelEmisor.Count > 0 AndAlso execResult.VerifierIcon = MessageBoxIcon.None,
                            MessageBoxIcon.Warning, execResult.VerifierIcon)

        If Not savePartiallyFailed Then
            MessageBox.Show($"Saved {what} to {IO.Path.GetFileName(execResult.WriterResult.OutputPath)}.{execResult.ChargenSummary}{execResult.VerifierSummary}{resumenAvisos}",
                            boxTitle, MessageBoxButtons.OK, iconoFinal)
        End If
    End Function

#If DEBUG Then
    ''' <summary>El `SaveContext` del guardado de la app. ⛔ RONDA 4 (rev-18 iii): salio de `LaunchSaveDialogAsync` SIN
    ''' cambios para que un arnes pueda leer el MISMO cableado (`ContextoDeGuardadoParaArnes`): antes el mutante "sin
    ''' `HojaDeListaPara`/`GetParsedNpc`" no tenia testigo, porque los gates arman su propio contexto.</summary>
    ''' <summary>⛔⛔ RONDA 16 (DECISIONES 21, rev-42): CONTADOR DE ARMADOS — superficie de arnes, hermana de
    ''' <c>PresetCategoryFilter.LlamadasABuildFiltered</c>.
    ''' <para>Armar el contexto NO es gratis: copia las SEIS listas de borradores (outfits, LVLI, ARMO, ARMA, MSWP,
    ''' marcados-para-borrar) y la decision del usuario es que un guardado masivo arme UNO, no uno por NPC. Sin
    ''' contarlo, esa decision no tiene testigo: el mutante "armalo adentro del delegado del overlay" vuelve a costar
    ''' N copias y la salida sale IDENTICA, o sea verde. En produccion cuesta un incremento de entero.</para>
    ''' <para>No se resetea sola — la pone en cero quien mide.</para></summary>
    Friend ContextosDeGuardadoArmadosParaArnes As Long = 0L
#End If

    Private Function NuevoContextoDeGuardado() As NpcOverrideSaver.SaveContext
#If DEBUG Then
        Threading.Interlocked.Increment(ContextosDeGuardadoArmadosParaArnes)
#End If
        ' ⛔ `.HeadParts` = LA MISMA INSTANCIA que el render y el bake, no una nueva: la Fase 1c compone
        ' el PNAM y la composición descarta lo que no resuelve, así que una sede sin borradores dejaría
        ' caer el head part propio del usuario sin un error. (El comentario va ACÁ y no adentro del
        ' inicializador: VB no acepta una línea de comentario donde espera el próximo miembro.)
        Return New NpcOverrideSaver.SaveContext With {
            .PluginManager = _pluginManager,
            .AppliedPresets = _appliedPresets,
            .RenderHost = _renderHost,
            .DataPath = _dataPath,
            .ApplyPresetOverlayToNpcData = AddressOf ApplyPresetOverlayParaGuardado,
            .MaterializarCategorias = AddressOf MaterializarCategoriasDelEditor,
            .AplicarEscalares = AddressOf AplicarEscalaresDelEditor,
            .HojaDeListaPara = AddressOf HojaDeListaPara,
            .GetParsedNpc = AddressOf _ctx.GetParsedNpc,
            .RunChargenBake = Function(npcFid As UInteger, anchor As String, srcPlugin As String,
                                        prog As IProgress(Of NpcOverrideSaver.SaveProgress)) _
                                   As Task(Of (Success As Boolean, Skipped As Boolean, Bundle As NpcFaceGenPacker.BakedNpcBundle, FailureMessage As String, TexWarning As String))
                                  Return RunChargenBake(npcFid, anchor, srcPlugin, prog)
                              End Function,
            .RunChargenPackBatch = Function(anchor As String,
                                             bundles As IReadOnlyList(Of NpcFaceGenPacker.BakedNpcBundle),
                                             excludeEntries As IReadOnlyList(Of String),
                                             prog As IProgress(Of NpcOverrideSaver.SaveProgress)) _
                                        As Task(Of (Summary As String, Success As Boolean))
                                       Return RunChargenPackBatch(anchor, bundles, excludeEntries, prog)
                                   End Function,
            .OutfitDrafts = New List(Of OutfitDraft)(_outfitDrafts),
            .LeveledListDrafts = New List(Of LeveledListDraft)(_leveledListDrafts),
            .ArmoDrafts = New List(Of ArmoDraft)(_armoDrafts),
            .ArmaDrafts = New List(Of ArmaDraft)(_armaDrafts),
            .MswpDrafts = New List(Of MswpDraft)(_mswpDrafts),
            .HdptDrafts = New List(Of HdptDraft)(_hdptDrafts),
            .TxstDrafts = New List(Of TxstDraft)(_txstDrafts),
            .FlstDrafts = New List(Of FlstDraft)(_flstDrafts),
            .HeadParts = _resHeadParts,
            .RecordsToRemove = New HashSet(Of UInteger)(_recordsToRemove),
            .AllocateDraftFormID = AddressOf AllocateDraftFormID
        }
    End Function

    ''' <summary>⛔⛔ RONDA 11 (aud-07): EL SEXO EFECTIVO de un NPC de la sesion, por LA MISMA funcion que el guardado
    ''' (<see cref="NpcOverrideSaver.SexoEfectivoParaGuardado"/>, sede <c>NpcTemplateMaterializer.SexoEfectivo</c>) y con el
    ''' MISMO contexto (<see cref="NuevoContextoDeGuardado"/>: cache de la sesion y `HojaDeListaPara`). La usa el Load de
    ''' LooksMenu (validacion de tintes y bundle de la plantilla de piel).
    ''' <para>⛔⛔ RONDA 16 (DECISIONES 21, rev-42): <paramref name="ctx"/> = EL CONTEXTO QUE YA HAY. Dentro de un
    ''' guardado lo trae el orquestador (una vez para todos los NPC); fuera de un guardado — Load de LooksMenu, Paste
    ''' Look, el panel — no hay ninguno y se arma el de la sesion, que es UNA llamada por click. Sigue habiendo un solo
    ''' dueño de la ley (<c>NpcOverrideSaver.SexoEfectivoParaGuardado</c> ⇒ <c>NpcTemplateMaterializer.SexoEfectivo</c>):
    ''' esto elige de donde sale el contexto, no quien contesta.</para></summary>
    Friend Function SexoEfectivoDeLaSesion(npc As NPC_Data,
                                           Optional ctx As NpcOverrideSaver.SaveContext = Nothing) As Boolean
        Return NpcOverrideSaver.SexoEfectivoParaGuardado(npc, If(ctx, NuevoContextoDeGuardado()))
    End Function

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (rev-18 iii): el contexto de guardado con el cableado EXACTO de la app.</summary>
    Friend Function ContextoDeGuardadoParaArnes() As NpcOverrideSaver.SaveContext
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        Return NuevoContextoDeGuardado()
    End Function

    ''' <summary>Costura de arnes (EstadoAbGate --variant-guardar): la entrada de guardado de un NPC tal como la arma el dialogo
    ''' (<see cref="TryBuildNpcSaveInput"/>).</summary>
    Friend Function NpcSaveInputParaArnes(npcFormID As UInteger) As NpcOverrideSaver.NpcSaveInput
        Return TryBuildNpcSaveInput(npcFormID)
    End Function

    ''' <summary>Costura de arnes (EstadoAbGate --variant-guardar): la sede de head parts con la que hornea la app (la que RunChargenBake
    ''' le pasa a FaceGenBuilder.BuildCharGen).</summary>
    Friend ReadOnly Property ResHeadPartsParaArnes As ResolucionDeHeadParts
        Get
            Return _resHeadParts
        End Get
    End Property
#End If

    ''' <summary>Loose FaceGen bake files the app could have written for <paramref name="npcFormID"/>, under
    ''' Data\ keyed by the record's ORIGIN plugin + FaceGen-local FormID. GAME-AWARE via
    ''' <see cref="NpcFaceGenPacker.FaceGenFileSpecs"/> (FO4: FaceGeom NIF + FaceCustomization _d/_msn/_s;
    ''' SSE: FaceGeom NIF + FaceGenData\FaceTint DDS), covering both the release and the <c>_2</c> debug
    ''' variant of every file that has one. Best-effort: returns every candidate; the caller deletes those
    ''' that exist. Empty when origin plugin or DataPath can't be resolved.</summary>
    Private Function ResolveNpcFaceGenLoosePaths(npcFormID As UInteger) As List(Of String)
        Dim paths As New List(Of String)
        If String.IsNullOrEmpty(_dataPath) Then Return paths
        Dim originPlugin = _pluginManager.GetOriginatingPluginName(npcFormID)
        If String.IsNullOrEmpty(originPlugin) Then Return paths
        Dim idLow = PluginManager.ToFaceGenLocalFormID(npcFormID)
        Dim game = Config_App.Current.Game

        ' Release names (debugSandbox:=False) + the debug _2 names — the bake may have written either.
        For Each debugSandbox In {False, True}
            For Each spec In NpcFaceGenPacker.FaceGenFileSpecs(game, originPlugin, idLow, debugSandbox)
                Dim full = IO.Path.Combine(_dataPath, spec.Source)
                If Not paths.Contains(full, StringComparer.OrdinalIgnoreCase) Then paths.Add(full)
            Next
        Next
        Return paths
    End Function

    ''' <summary>Delete the given loose FaceGen bake files, each best-effort: skip if absent, swallow IO errors
    ''' so a single locked/missing file can't abort the batch. BA2-PACKED bakes are NOT touched here — removing
    ''' an entry from a shared FaceGen BA2 needs a full repack, out of scope for the delete path (TODO): a
    ''' deleted NPC whose bake lives only inside a BA2 keeps that entry until the archive is rebuilt.</summary>
    Private Sub DeleteFaceGenLooseFiles(paths As IEnumerable(Of String))
        If paths Is Nothing Then Return
        For Each p In paths
            If String.IsNullOrEmpty(p) Then Continue For
            Try
                If IO.File.Exists(p) Then IO.File.Delete(p)
            Catch ex As Exception
                Logger.LogLazy(Function() $"[MARK-DELETE] could not delete FaceGen loose '{p}': {ex.GetType().Name}: {ex.Message}")
            End Try
        Next
    End Sub

    ''' <summary>Build the per-NPC save input from a FormID: fetch + type-safe parse the raw record,
    ''' y resolve its source plugin. Returns Nothing when the
    ''' record is missing or not an NPC_. Note: after a prior Save this session mounted an auto-gen
    ''' override (MergeOverridePlugin), GetRecord returns that override — re-saving then uses the
    ''' saved state as its base, which is the intended "saved override is the new baseline" behaviour.</summary>
    Private Function TryBuildNpcSaveInput(npcFormID As UInteger) As NpcOverrideSaver.NpcSaveInput
        If npcFormID = 0UI Then Return Nothing
        Dim rawRecord = _pluginManager.GetRecord(npcFormID)
        If rawRecord Is Nothing OrElse rawRecord.Header.Signature <> "NPC_" Then Return Nothing
        Dim sourcePluginName = If(rawRecord.SourcePluginName, "")
        Dim rawNpcSpec = RecordParsers.ParseNPC(rawRecord, _pluginManager)
        If rawNpcSpec Is Nothing Then Return Nothing
        Dim npc As NPC_Data = Nothing
        _ctx.NpcCache.TryGetValue(npcFormID, npc)

        Return New NpcOverrideSaver.NpcSaveInput With {
            .NpcFormID = npcFormID,
            .Npc = If(npc, rawNpcSpec),
            .RawRecord = rawRecord,
            .RawNpcSpec = rawNpcSpec,
            .SourcePluginName = sourcePluginName
        }
    End Function

    ''' <summary>Saca del overlay de un NPC los campos que ya persistio el ESP tras un Save exitoso, dejando
    ''' solo los que son F4SE-only y no tienen equivalente en el record - el MISMO conjunto que persiste el
    ''' sidecar .bssliders (sliders de BodyMorphs, template de piel y overlays/tatuajes de LM). Los campos del
    ''' ESP ya estan en el override guardado, asi que soltarlos evita que un overlay redundante re-aplique los
    ''' mismos valores.
    ''' <para>Es el espejo de <see cref="HydrateAppliedPresetsFromSidecars"/>: el overlay residual tiene que ser
    ''' estructuralmente identico al de una hidratacion fresca desde el sidecar, o el re-render post-save
    ''' muestra un estado distinto del que se veria reabriendo la app (de ahi el bug de "los tatuajes
    ''' desaparecen tras Save": el sidecar en disco los tenia y el overlay en memoria se rearmaba sin
    ''' ellos).</para>
    ''' <para>Si no queda nada no-ESP, el overlay se elimina entero. True si queda overlay residual, o sea si el
    ''' sidecar en disco conserva una fila para este NPC.</para></summary>
    Private Function StripEspFieldsFromOverlay(npcFormID As UInteger) As Boolean
        Dim overlay = NpcRecordOverlay.OverlayDeAutoria(npcFormID, _appliedPresets)
        If overlay Is Nothing Then Return False

        ' Round-trip through the sidecar's own entry type: EntryFromPreset keeps exactly the fields
        ' MergeOneNpcIntoSidecar persists, and ApplyEntryToPreset rebuilds them exactly like a fresh
        ' hydration — the residual is "structurally identical to a sidecar hydration" BY CONSTRUCTION,
        ' so the mirrors can no longer drift. NOT a hand-rolled field-by-field copy: one here once missed
        ' BodyMorphsKeyed + SseCustomMorphs + SseSculptHead/Parts + SseTintTexOverride, which a second
        ' Save then silently wiped from the sidecar on disk.
        Dim entry = BssliderSidecar.EntryFromPreset(overlay, "", "")
        If entry.HasAnything Then
            Dim residual As New LooksmenuLoader.LooksmenuPreset()
            BssliderSidecar.ApplyEntryToPreset(entry, residual)
            _appliedPresets(npcFormID) = residual
            Return True
        End If
        _appliedPresets.Remove(npcFormID)
        Return False
    End Function

    ''' <summary>Part 2 del guardado: los records que el Save deja caer del plugin destino DESAPARECEN del modelo en memoria
    ''' (NEW → afuera; OVERRIDE → vuelve la base). Extraida del cuerpo del Save (1-oct-2026, aud-B-01) para que un arnes la
    ''' ejerza; el cuerpo es el de siempre.
    ''' <para>⛔ Un record que cae CAMBIA lo que heredan sus herederos (Base Data: el nombre y, si es hoja de una lista, el
    ''' conjunto de nombres). Por eso, despues de reconstruir los caches del modelo, pasa por LA SEDE del refresco de la sesion
    ''' (<see cref="RefrescarSesionTrasCambioDeRecords"/>), igual que el Reset: antes reconstruia la fila con los nombres
    ''' heredados de ANTES del Save.</para></summary>
    Private Sub QuitarDelModeloLosRecordsCaidos(droppedFromTarget As List(Of UInteger))
        Dim removedAny As Boolean = False
        For Each fid In droppedFromTarget
            RevertAppOverrideInMemory(fid)   ' PluginManager: drop NEW / revert OVERRIDE + targeted parse-cache invalidate
            QuitarMarcaDePendiente(fid)
            _npcRecordOverrides.Remove(fid)
            ' Drop the LooksMenu overlay too. The saver's Phase 3b already PRUNED this NPC from the .bssliders
            ' sidecar + BodyGen .ini on disk (via _recordsToRemove), but the overlay is the in-memory SOURCE the
            ' sidecar is built from (MergeOneNpcIntoSidecar reads _appliedPresets). Leaving it behind desyncs
            ' memory from disk and would RESURRECT the pruned sidecar entry on the next save. A deleted NEW record
            ' / reverted OVERRIDE discards all authored appearance, so the whole overlay goes.
            _appliedPresets.Remove(fid)
            Dim baseRec = _pluginManager.GetRecord(fid)
            If baseRec Is Nothing OrElse baseRec.Header.Signature <> "NPC_" Then
                ' NEW authored record → gone from the load order. Drop every model entry for it.
                _allNPCs.RemoveAll(Function(n) n IsNot Nothing AndAlso n.FormID = fid)
            Else
                ' OVERRIDE reverted → re-parse the now-winning base record and replace it in the model.
                Dim baseNpc = NpcRecordOverlay.GetParsedNpc(fid, _pluginManager)
                If baseNpc IsNot Nothing Then
                    Dim replaced = False
                    For i = 0 To _allNPCs.Count - 1
                        If _allNPCs(i) IsNot Nothing AndAlso _allNPCs(i).FormID = fid Then
                            _allNPCs(i) = baseNpc
                            replaced = True
                            Exit For
                        End If
                    Next
                    If Not replaced Then _allNPCs.Add(baseNpc)
                End If
            End If
            removedAny = True
        Next
        If removedAny Then
            ' NO se ordena aca: en este punto `_npcSortKeyCache` todavia tiene la clave del override que
            ' se acaba de tirar, asi que ordenar ahora usaria el nombre VIEJO. Quien re-siembra las claves
            ' es `RebuildTreeModelCache` (y ordena al terminar); si el refresco de la sesion de abajo cambia algun
            ' nombre heredado, vuelve a ordenar.
            ' Rebuild the model caches from the mutated _allNPCs (drops the NEW record from NpcCache/searchable/
            ' display too), then repopulate the tree so the phantom node is gone.
            RebuildTreeModelCache()
            ' ⛔ aud-B-01: los nombres heredados (y los conjuntos) con los records YA revertidos -- la cache de la sesion
            ' acaba de reconstruirse desde `_allNPCs`. Refresca los derivados de los que cambiaron; si alguno cambio, ordena.
            If RefrescarSesionTrasCambioDeRecords(Nothing) Then OrdenarNpcs()
            PopulateNPCTree(_pendingTreeFilter)
        End If
    End Sub

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes (1-oct-2026, aud-B-01): la Part 2 del guardado sobre los FormID dados.</summary>
    Friend Sub QuitarDelModeloLosRecordsCaidosParaArnes(fids As List(Of UInteger))
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.QuitarDelModeloLosRecordsCaidosParaArnes")
        QuitarDelModeloLosRecordsCaidos(fids)
    End Sub
#End If

    ''' <summary>Post-save re-read (Step 6). Mounts the just-written plugin as the top override so
    ''' GetRecord returns the saved state, then RE-PARSES each written NPC into _ctx.NpcCache / _allNPCs.
    ''' That re-parse is load-bearing: GetParsedNpc memoizes per load order (only cleared on a load-order
    ''' change, InvalidateParseCaches), so without it the render keeps resolving the STALE pre-save parse
    ''' and the saved outfit (DOFT) / tints / morphs / headparts silently revert in the preview until the
    ''' app is reopened — even though the ESP on disk is correct. For each written NPC: strip the ESP fields
    ''' from its overlay, clear its dirty mark (no longer bold), refresh its cached parse, and move it to the
    ''' saved plugin's tree group. Re-renders the currently-loaded NPC when it was among those saved so the
    ''' preview drops the overlay and shows the clean saved record.</summary>
    Private Async Function ApplyPostSaveReadback(writtenFormIDs As List(Of UInteger), savedPluginPath As String,
                                                 draftFormIdMap As Dictionary(Of UInteger, UInteger),
                                                 sidecarWritten As Boolean) As Task
        ' NOTE: the pending-removal marks (_recordsToRemove) are deliberately NOT cleared here. They're kept for
        ' the session so (a) a removed record never reappears in the "my records" lists even if the in-memory
        ' re-mount below leaves a stale override, and (b) every subsequent Save re-applies the removal (Phase 2a
        ' skip is idempotent). On the next app launch the rewritten plugin no longer contains them, so they're
        ' genuinely gone. The marks are excluded from GetAuthoredRecords/GetAuthoredOutfitFormIDs meanwhile.

        Dim mergeOk As Boolean = True
        Try
            _pluginManager.MergeOverridePlugin(savedPluginPath)
        Catch ex As Exception
            mergeOk = False
            Logger.LogLazy(Function() $"[SAVE-READBACK] MergeOverridePlugin failed for {savedPluginPath}: {ex.Message}")
        End Try

        ' ⛔⛔ SIN RE-MONTAJE NO SE SUELTA NADA DE LA SESION (decision del usuario, 19-sep). El ESP en disco
        ' quedo escrito, pero el estado GUARDADO no entro a la sesion: el overlay y el override del editor son la
        ' UNICA copia en memoria de lo que el usuario edito. Soltarlos aca --strip del overlay, `Remove` del
        ' override, `ClearNpcDirty`-- dejaba al NPC mostrando la cara PRE-edicion, sin negrita y sin nada que
        ' reintentar, con el archivo en disco correcto: tres verdades incoherentes. Conservando las tres cosas el
        ' NPC sigue sucio, el preview sigue mostrando lo editado y el Save siguiente vuelve a intentar el montaje.
        ' ⛔ QUE DEVUELVE `GetRecord` DESPUES DE UN MONTAJE FALLADO: depende de DONDE fallo, y no es "el viejo"
        ' siempre. `MergeOverridePlugin` (`PluginManager.vb:425-472`) hace `reader.Load(filePath)` ANTES de tomar
        ' el write lock, asi que la falla TIPICA --archivo tomado por el juego, MO2 o un antivirus-- deja el
        ' universo intacto con el record viejo. Pero si revienta DENTRO de la seccion critica, `PurgeRecordsOwnedBySlot`
        ' y `Plugins(i) = reader` ya corrieron y `MergeRecords` no: un record NUEVO authoreado por la app puede
        ' quedar en NADA (`GetRecord` devuelve Nothing). Lo que vale en los dos casos, y es lo que esta guarda
        ' necesita, es que el estado guardado NO esta en la sesion.
        ' ⛔ Y SALE ACA, no rama por rama: las cuatro cosas que siguen (invalidar el picker, promover borradores,
        ' el bucle por NPC y el re-render) ya no se hacen, asi que `mergeOk` tiene UN consumidor. Gatear cada una
        ' por separado --como estaba en dos de las cuatro-- es tener cuatro lugares donde decidir lo mismo.
        If Not mergeOk Then
            ' ⛔ PERO EL SIDECAR SI SE ANOTA, porque no depende del montaje: si `WriteBssliders` estaba puesto, la
            ' fila de cada NPC YA se rehizo en disco desde este mismo overlay. La pertenencia se calcula con la
            ' MISMA pregunta que usa el strip (`EntryFromPreset(...).HasAnything`, que es lo que
            ' `StripEspFieldsFromOverlay` devuelve) y sin mutar nada. Sin esto, el unico consumidor
            ' --el ruteo WYSIWYG del Reset (`MenuItemResetOverlay_Click`)-- se quedaba creyendo que el NPC no
            ' tiene fila y el Save siguiente no la podaria.
            If sidecarWritten Then
                For Each fid In writtenFormIDs
                    Dim ov = NpcRecordOverlay.OverlayDeAutoria(fid, _appliedPresets)
                    Dim tieneFila = ov IsNot Nothing AndAlso BssliderSidecar.EntryFromPreset(ov, "", "").HasAnything
                    If tieneFila Then _sidecarBackedNpcs.Add(fid) Else _sidecarBackedNpcs.Remove(fid)
                Next
            End If
            Dim cuantos = writtenFormIDs.Count
            Logger.LogLazy(Function() $"[SAVE-READBACK] re-mount FAILED => session state PRESERVED for {cuantos} NPC(s): " &
                                      "overlay, record override and dirty mark kept so the next Save retries.")
            ' ⛔⛔ AVISARLE AL USUARIO ESTA PENDIENTE Y ES DECISION SUYA, NO DE ACA. Conservar el estado sirve
            ' para REINTENTAR, y hoy el usuario no se entera: el ultimo dialogo que ve es "Saved N NPC(s)" --
            ' `savePartiallyFailed` sale de `execResult.Success`, que se decide ANTES de este re-montaje-- mientras
            ' el NPC le queda en negrita y con la edicion viva.
            ' ⛔ ACA SE PUSO UN `MessageBox` PROPIO Y SE SACO: dejaba DOS dialogos seguidos, el segundo
            ' desmintiendo al primero, que es exactamente lo que prohibe la ley de la falla parcial unas pantallas
            ' mas arriba ("dos dialogos seguidos, el segundo diciendo que salio todo bien, es peor que no decir
            ' nada"). Si se decide avisar, la sede NO es esta: esta funcion tiene que DEVOLVER el fallo y el
            ' llamador meterlo en `savePartiallyFailed`, que es la perilla que ya existe para "el ESP salio pero
            ' una fase posterior no" y que ademas suprime el box final.
            Return
        End If

        Dim savedPluginName = IO.Path.GetFileName(savedPluginPath)

        ' The merge just changed the record universe the FormID picker enumerates (new/override ARMA/ARMO/
        ' MSWP/etc. from the saved plugin). Invalidate here too: the draft-promote path reaches
        ' BuildOutfitUniverse (which also invalidates), but a Save with no drafts to promote returns early
        ' from PromoteSavedDrafts before that — so this guarantees no stale picker rows after any save.
        FormIdPicker_Form.InvalidateSignatureCache()

        ' ⛔⛔ INVALIDACIÓN POR CLASE, y va ACÁ —al lado de la del picker— y NO adentro de
        ' `PromoteSavedDrafts`. Ahí estaba, y estaba MAL: esa función retorna temprano dos veces
        ' (`draftFormIdMap.Count = 0` y `realGlobal.Count = 0`) y **un OVERRIDE no aporta ninguna entrada
        ' al mapa** —el writer saltea los overrides en las diez vueltas que lo llenan, `If oe.IsOverride
        ' Then Continue For`—, así que un guardado que tocó sólo overrides no invalidaba nada. Medido:
        ' 447 overrides de HDPT en Fallout 4 y 135 en Skyrim. El síntoma era el que el propio comentario
        ' de la invalidación describía: editar un HDPT que ya existe, guardar, y seguir viendo el viejo
        ' hasta recargar el orden de carga. Lo levantó la revisión adversarial [rev-21].
        '
        ' Y la condición correcta no es «promovió provisionales» ni «emitió borradores» sino la que el
        ' comentario de arriba ya usa para el picker: **el merge acaba de cambiar el universo de
        ' records**, así que toda vista REAL cacheada quedó vieja, venga de un record nuevo, de un
        ' override o de una preservación. Mismo alcance y mismo costo que la del picker.
        '
        ' Dos dueños:
        '   · la sede de head parts cachea las vistas REALES por FormID. El `_hdptCache` que había antes
        '     tenía la MISMA ventana, así que esto también cierra un defecto anterior a la ola.
        '   · `NpcFilterIndex` declara que sobrevive a un guardado de NPC porque «an NPC_ save cannot
        '     change an HDPT/ARMO/RACE» — y con borradores de ARMO eso YA era falso antes de esta ola.
        ' Se invalida POR CLASE y no por firma: así queda UNA ley y de paso se cierra el de ARMO, que
        ' estaba roto. Decisión J del usuario (20-sep).
        _resHeadParts.InvalidarTodo()
        _filterIndex?.InvalidateAll()

        ' Promote the just-written OTFT/LVLI drafts to real records BEFORE re-rendering: remap any overlay /
        ' remaining-draft reference that still points at a provisional FormID to the real record, drop the
        ' persisted drafts, and refresh the outfit universe so they reappear in the editor as real records.
        PromoteSavedDrafts(draftFormIdMap, savedPluginName)
        Dim reloadFid As UInteger = If(_renderHost?.LastRenderedState IsNot Nothing, _renderHost.LastRenderedState.RootNpcFormID, 0UI)
        Dim treeChanged = False
        Dim ordenSucio = False

        For Each fid In writtenFormIDs
            Dim keptF4seResidual = StripEspFieldsFromOverlay(fid)
            ' Keep the sidecar-backed set in sync with what the save just did to disk: with WriteBssliders
            ' on, MergeOneNpcIntoSidecar rebuilt this NPC's row from the SAME overlay the residual came
            ' from, so "residual kept" ⟺ "row on disk". With it off, the sidecar was not touched — leave
            ' the membership alone. Consumer: MenuItemResetOverlay_Click's WYSIWYG dirty routing.
            If sidecarWritten Then
                If keptF4seResidual Then _sidecarBackedNpcs.Add(fid) Else _sidecarBackedNpcs.Remove(fid)
            End If
            ' The authored NPC-record override is now in the saved plugin (re-read as this NPC's new baseline
            ' below), so drop it — leaving it would just re-apply identical values on the next save. Mirror of
            ' StripEspFieldsFromOverlay for the record-field overrides.
            _npcRecordOverrides.Remove(fid)
            ClearNpcDirty(fid)

            ' Re-parse the saved override as this NPC's new baseline. MergeOverridePlugin mounted the
            ' written plugin on top, so GetRecord(fid) now returns the override — but _ctx.NpcCache still
            ' memoizes the PRE-save parse (it is only cleared on a load-order change, InvalidateParseCaches).
            ' Without refreshing it here, every later GetParsedNpc — and therefore the re-render's outfit
            ' (DOFT) / tints / morphs / headparts resolution — reads the stale pre-edit record, so the saved
            ' changes silently revert in the preview until the app is reopened (the reported "outfit not
            ' saved" bug: the ESP on disk is correct, only the in-session readback was stale). Replace the
            ' instance in BOTH _ctx.NpcCache and _allNPCs (they share NPC_Data instances) so the render and
            ' the tree/display stay in sync, and re-derive the tree group from the freshly-parsed plugin name.
            Dim staleNpc As NPC_Data = Nothing
            _ctx.NpcCache.TryGetValue(fid, staleNpc)
            Dim oldPluginName As String = If(staleNpc IsNot Nothing, staleNpc.PluginName, Nothing)
            Dim freshNpc = NpcRecordOverlay.GetParsedNpc(fid, _pluginManager)
            If freshNpc IsNot Nothing Then
                _ctx.NpcCache(fid) = freshNpc
                For i = 0 To _allNPCs.Count - 1
                    If _allNPCs(i) IsNot Nothing AndAlso _allNPCs(i).FormID = fid Then
                        _allNPCs(i) = freshNpc
                        Exit For
                    End If
                Next
                ' Un Save puede cambiar FullName o EditorID, y de esos dos salen los TRES caches
                ' derivados. Se refrescan con la MISMA funcion que usa el editor de NPC, no con una
                ' copia: tener las dos implementaciones es como se llegó a que el filtro buscara por el
                ' nombre nuevo mientras el nodo seguía etiquetado con el viejo.
                RefrescarCachesDerivados(freshNpc, ordenarAhora:=False)
                ' Un save puede cambiar head parts / skin / outfit, asi que todo resultado del filtro
                ' avanzado calculado desde este record esta viejo. Se tira ENTERO (no por FormID) porque
                ' este NPC puede ser el template de cualquier cantidad de otros.
                _filterIndex?.InvalidateNpcState()
                ' La lista se REORDENA una sola vez al salir del bucle: refrescar la clave sin reacomodar
                ' dejaria el arbol mostrando el nombre nuevo en la posicion vieja.
                ordenSucio = True
                ' ⛔ Y SE REPUEBLA SIEMPRE. Acá hubo un detector que decidía si repoblar comparando la
                ' etiqueta "vieja" contra la nueva, y estaba ENVENENADO: la etiqueta "vieja" salía de
                ' `_npcDisplayLabelCache`, que el editor de NPC YA HABÍA PISADO antes de llegar acá. Las
                ' dos eran iguales siempre, así que por el label no repoblaba nunca; lo tapaba el chequeo
                ' de plugin de más abajo, que es True la PRIMERA vez que se guarda a un plugin nuevo y
                ' False de ahí en más. Escenario medido: renombrar → Save → renombrar → Save al MISMO
                ' plugin ⇒ el árbol quedaba con el nombre viejo. Es el defecto que reportó el usuario.
                '
                ' El arreglo NO es un detector mejor. Un detector ya falló dos veces en este mismo bloque
                ' (antes por la guarda `oldLabel IsNot Nothing`, después por el envenenamiento) y además
                ' no puede ser confiable: la MISMA clave tiene N filas en el árbol —el NPC cuelga de su
                ' plugin y de cada LVLN— así que comparar contra una no dice nada de las otras. Repoblar
                ' siempre saca la condición que se podía equivocar. `FilaDeArbol.Texto` es una COPIA que
                ' hace `PopulateNPCTree`, y el renombre además MUEVE la fila de lugar, así que reescribir
                ' el texto tampoco alcanzaría.
                treeChanged = True
            End If
        Next

        ' Una sola pasada de orden para todos los NPC guardados, no una por NPC.
        If ordenSucio Then OrdenarNpcs()

        ' When the tree grouping OR any saved NPC's display label changed, rebuild it and re-focus the
        ' loaded NPC. El foco del arbol es COSMETICO: el re-render va SIEMPRE por el bloque de abajo.
        '
        ' ⛔⛔⛔ ACA HABIA UN `Return` QUE SE COMIA EL RE-RENDER, y el comentario que lo justificaba decia
        ' "the AfterSelect handler re-renders it from the clean record". Fue cierto: hasta 1.5.7 la linea era
        ' `TreeViewNPCs.SelectedNode = moved(0)  ' fires AfterSelect -> reload (clean state)`. Al reemplazar el
        ' `TreeView` por el `VirtualTreeList` (551df68, 21-ago) la linea paso a `EnfocarClave` y el `Return` se
        ' quedo, con lo cual el readback DEJO DE RE-RENDERIZAR al NPC en pantalla:
        '   · `EnfocarClave` solo levanta `FilaEnfocada`, y ese handler (`TreeViewNPCs_FilaEnfocada`) repuebla el
        '     panel de detalles y NADA mas;
        '   · el render cuelga de `SeleccionCambiada` (`RestartSelectionDebounce`), que NO se levanta cuando la
        '     fila ya estaba en la seleccion --su guarda es `Not EstaEnLaSeleccion(fila)` en
        '     `VirtualTreeList.OnSelectedIndexChanged`, y la seleccion se guarda POR CLAVE, asi que sobrevive al
        '     repoblado--, que es exactamente el caso del NPC que el usuario acaba de guardar.
        ' Consecuencia: el visor se quedaba con el ULTIMO cuadro (correcto, con el overlay) y `LastRenderedState`
        ' con el record PRE-Save. El defecto que reporto el usuario sale de ahi: `RecordEfectivoParaAutoria`
        ' siembra los editores desde `LastRenderedState.RecordBase`, y como el Save ya le habia sacado los tints
        ' al overlay (`StripEspFieldsFromOverlay`), Edit Face volvia a sembrarlos DEL RECORD -- del viejo. Se veian
        ' las capas de antes de editar con el ESP en disco correcto. Igual para MSDK, FMRI/FMRS, FMIN y head parts,
        ' y para todo el resto de los lectores de `LastRenderedState` (altura en Edit Body, piel en vivo, picker).
        If treeChanged Then
            PopulateNPCTree(_pendingTreeFilter)
            If reloadFid <> 0UI Then
                ' Una sola llamada: busca por clave en TODO el árbol —también dentro de grupos
                ' cerrados—, abre lo que haga falta, lo trae a la vista y lo enfoca. Antes eran cuatro
                ' pasos y el `Find` no veía lo que no estuviera expandido.
                TreeViewNPCs.EnfocarClave($"NPC_{reloadFid:X8}")
            End If
        End If

        ' ⛔ Y NO SE RENDERIZA DOS VECES. Si la fila del NPC mostrado NO estaba en la seleccion --el usuario tenia
        ' enfocada una LVLN y el visor mostraba su tirada-- el `Clear`+`Add` de `EnfocarClave` SI pasa la guarda de
        ' `OnSelectedIndexChanged` y levanta `SeleccionCambiada`, asi que el debounce ya va a renderizar este mismo
        ' NPC desde la cache recien refrescada. Encimarle el render explicito tira un resolve entero y hace
        ' parpadear el visor (`RenderFromCurrentSelection` limpia el preview antes de empezar). El cuadro final
        ' saldria bien igual por `_previewRequestVersion`; lo que se evita es el trabajo y el parpadeo.
        ' ⛔ EL TICK RENDERIZA ESTE MISMO NPC, no otro: `EnfocarClave` hace `_seleccionadas.Clear()` + `Add` de su
        ' clave antes de anunciar, asi que `_selectedNpcFormIDs` queda con UN FormID, el de `reloadFid`. Y el timer
        ' no puede venir armado de un gesto anterior al Save: entre el click del arbol y este punto hay un
        ' `ShowDialog` que bombea mensajes, y el tick se desarma en su primera linea.
        ' ⚠️ DOS DIFERENCIAS DECLARADAS del camino del debounce contra el explicito: (1) pasa por
        ' `ClearPreviewImmediate`, asi que si ese render corta por "No meshes found" el visor queda VACIO --no con
        ' el ultimo cuadro--; (2) el render NO queda `Await`-eado, asi que al volver de esta funcion
        ' `LastRenderedState` sigue siendo el PRE-Save por ~180 ms mas lo que dure el render. Censado: ninguno de
        ' los pasos que el llamador hace despues lo lee.
        ' ⛔⛔ HUECO DECLARADO, Y YA NO ES EL DE LA SIEMBRA: el estado se publica al FINAL del render
        ' (`PublicarEstadoMostrado`, llamado desde `RenderCurrentStateAsync`), y ese camino tiene salidas tempranas
        ' --sin `CurrentBaseState`, version de pedido vieja, y plan sin mallas ("No meshes found")--. Si el render
        ' sale por una de ellas, `LastRenderedState` SIGUE siendo el PRE-Save. La SIEMBRA de los editores ya no
        ' depende de eso (la fecha de la base la declara vencida y `RecordEfectivoParaAutoria` recalcula), pero los
        ' OTROS lectores del estado si: la altura de Edit Body, la piel en vivo y el picker de atuendo. Cerrarlo es
        ' mover quien publica el estado, que es un cambio de alcance y no entra en este arreglo.
        If reloadFid <> 0UI AndAlso writtenFormIDs.Contains(reloadFid) AndAlso Not _selectionDebounceTimer.Enabled Then
            Dim npc As NPC_Data = Nothing
            If _ctx.NpcCache.TryGetValue(reloadFid, npc) AndAlso npc IsNot Nothing Then
                Try
                    ' ⛔ La costura recibe la INSTANCIA, no el FormID: lo que este bloque tiene que probar es que
                    ' el re-render sale del parse RECIEN refrescado (`_ctx.NpcCache(fid) = freshNpc`, arriba). Con
                    ' el FormID el arnes volveria a pedirlo por su cuenta y mediria su propia consulta.
#If DEBUG Then
                    If RenderPostSaveParaArnes IsNot Nothing Then
                        Await RenderPostSaveParaArnes(npc)
                    Else
#End If
                        Dim version = Interlocked.Increment(_previewRequestVersion)
                        Await LoadNPCOnDemandAsyncFromExisting(npc, version)
#If DEBUG Then
                    End If
#End If
                Catch ex As Exception
                    Logger.LogLazy(Function() $"[SAVE-READBACK] re-render failed: {ex.Message}")
                End Try
            End If
        End If
    End Function

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes: el re-render del readback. Un MainForm de arnes no tiene preview --
    ''' `LoadNPCOnDemandAsyncFromExisting` no puede correr sin control-- y sin nada en su lugar un testigo del
    ''' readback PASARIA EN VACIO: con `_renderHost` en Nothing, `reloadFid` es 0, no hay estado publicado y
    ''' `RecordEfectivoParaAutoria` cae a la rama del parse fresco, que contesta bien con `Return` y sin el.
    ''' <para>El arnes la implementa publicando un estado armado desde la instancia que recibe, que es lo que el
    ''' render hace con ella. Nothing (produccion) = el camino real, sin una sola rama de mas.</para></summary>
    Friend RenderPostSaveParaArnes As Func(Of NPC_Data, Task) = Nothing
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes: si el debounce del render esta armado. La necesita el testigo del readback
    ''' para NO leer un falso rojo: el re-render explicito se saltea cuando el debounce ya va a renderizar
    ''' (arriba), y en un arnes NO HAY BOMBA DE MENSAJES, asi que si algo levanta `SeleccionCambiada` el timer
    ''' queda armado PARA SIEMPRE y el readback deja de renderizar en todos los sujetos siguientes. Eso seria un
    ''' rojo por el arnes, no por el codigo: el testigo lo afirma antes de cada corrida y lo declara NO MEDIDO.</summary>
    Friend ReadOnly Property DebounceDeRenderArmadoParaArnes As Boolean
        Get
            EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
            Return _selectionDebounceTimer IsNot Nothing AndAlso _selectionDebounceTimer.Enabled
        End Get
    End Property
#End If

#If DEBUG Then
    ''' <summary>⛔ Costura de arnes: la entrada al readback del Save, que es `Private`. Los valores por defecto
    ''' son los de un guardado sin borradores y sin sidecar; el testigo que mide el re-render no los necesita.</summary>
    Friend Function ReadbackParaArnes(writtenFormIDs As List(Of UInteger), savedPluginPath As String,
                                      Optional draftFormIdMap As Dictionary(Of UInteger, UInteger) = Nothing,
                                      Optional sidecarWritten As Boolean = False) As Task
        EsperarLaCargaParaArnes()   ' F1-H7 (rv-39): the load's task first
        UniversoDeLaCarga.Tocado("MainForm.ReadbackParaArnes")
        Return ApplyPostSaveReadback(writtenFormIDs, savedPluginPath,
                                     If(draftFormIdMap, New Dictionary(Of UInteger, UInteger)), sidecarWritten)
    End Function
#End If

    ''' <summary>Promote the OTFT/LVLI drafts just written into the saved plugin to real records. For each
    ''' (provisional → file-local real) the writer reported, resolve the GLOBAL FormID of the now-mounted
    ''' record, then: (1) remap any overlay outfit override still pointing at the provisional; (2) remap any
    ''' SURVIVING draft's internal reference (OTFT items / LVLI entries) to a promoted one; (3) drop the
    ''' promoted drafts from the in-memory sets (they are real records now, enumerated from the load order);
    ''' (4) rebuild the outfit universe so the real records surface in the editor. No-op when the map is
    ''' empty. MUST run after <see cref="PluginManager.MergeOverridePlugin"/> so the file-local→global
    ''' resolution sees the mounted plugin (handles full and ESL slots like the record re-read).</summary>
    Private Sub PromoteSavedDrafts(draftFormIdMap As Dictionary(Of UInteger, UInteger), savedPluginName As String)
        If draftFormIdMap Is Nothing OrElse draftFormIdMap.Count = 0 Then Return

        Dim realGlobal As New Dictionary(Of UInteger, UInteger)
        For Each kv In draftFormIdMap
            Dim g = _pluginManager.ResolveReferencedFormID(savedPluginName, kv.Value)
            ' A still-provisional result means the plugin didn't resolve (e.g. not mounted) — skip it so we
            ' never rewrite a reference to a bogus FormID or drop a draft that wasn't actually persisted.
            If g <> 0UI AndAlso Not Borradores.EsFormIdDeBorrador(g) Then realGlobal(kv.Key) = g
        Next
        If realGlobal.Count = 0 Then Return

        ' (1) Overlays: an outfit override OR a skin (WNAM) override still aimed at a promoted draft → its real
        ' record. (For the NPCs just saved this is redundant — their overlay is reconciled right after — but it's
        ' what keeps a DIFFERENT NPC that shares the same draft pointing at the real record, not a dead provisional.)
        For Each ov In _appliedPresets.Values
            If ov Is Nothing Then Continue For
            Dim mapped As UInteger
            If ov.DefaultOutfitFormIDOverride.HasValue AndAlso realGlobal.TryGetValue(ov.DefaultOutfitFormIDOverride.Value, mapped) Then
                ov.DefaultOutfitFormIDOverride = mapped
            End If
            If ov.SkinFormIDOverride.HasValue AndAlso realGlobal.TryGetValue(ov.SkinFormIDOverride.Value, mapped) Then
                ov.SkinFormIDOverride = mapped
            End If
            ' ⛔⛔ LOS DOS QUE FALTABAN, Y SIN ELLOS LA CAPACIDAD NUEVA ESCRIBE BASURA. El censo de
            ' referrers ya mira estos dos campos (para que «Delete» no diga que nadie los apunta), pero
            ' CENSAR y REMAPEAR son cosas distintas: un borrador elegido acá lleva FormID provisional
            ' `0xFF…`, y si nadie lo reescribe al promover, el NPC queda apuntando a un record que no
            ' existe — la textura de cabeza se pierde EN SILENCIO y el atuendo de dormir también
            ' (`NpcRecordOverlay` lo vuelca a `sr.SleepingOutfit`).
            ' ⛔ NO cambia ningún .esp existente: hasta esta ola esos dos selectores no ofrecían
            ' borradores, así que es IMPOSIBLE que un archivo ya guardado tenga un 0xFF ahí. Verificado.
            If ov.HeadTextureFormIDOverride.HasValue AndAlso realGlobal.TryGetValue(ov.HeadTextureFormIDOverride.Value, mapped) Then
                ov.HeadTextureFormIDOverride = mapped
            End If
            If ov.SleepOutfitFormIDOverride.HasValue AndAlso realGlobal.TryGetValue(ov.SleepOutfitFormIDOverride.Value, mapped) Then
                ov.SleepOutfitFormIDOverride = mapped
            End If
            ' ⛔⛔ Y LA LISTA DE HEAD PARTS, que el censo de referrers mira y el remapeo no tocaba. Un HDPT
            ' BORRADOR llega a `ov.HeadPartFormIDs` por el selector de Edit Face —`EditFace_Form` lista
            ' `HdptDrafts()`—, y `NpcRecordOverlay` vuelca esa lista al `PNAM` del NPC. Sin remapear, el NPC
            ' guardado apunta a un head part que no existe: la pieza no se dibuja y no hay aviso.
            '    Es la MISMA ley que las cuatro líneas de arriba —censar y remapear son cosas distintas—,
            ' sobre campos que son listas en vez de escalares.
            ' ⛔ `SuppressedRawHeadPartFormIDs` NO entra, y NO es un olvido: sus miembros salen del PNAM
            ' CRUDO del NPC (`HeadPartResolver.ComputeReplacedParentOrphanMisc`), o sea FormID REALES —
            ' nunca un provisional. Es la misma rama que el censo de referrers declara MUERTA POR FORMATO
            ' al lado (`GetDraftReferrers`: «NO HAY CASO MEDIDO que la ejercite»). Remapearla sería código
            ' sin sujeto, que es lo que hace que un gate mida su propio fixture.
            RemapearLista(ov.HeadPartFormIDs, realGlobal)
        Next

        ' (2) y (3): remapear las referencias de los borradores que SOBREVIVEN, re-publicar la foto de
        ' los de ARMO que quedaron tocados, y dropear los promovidos. La ley vive en `Borradores` porque
        ' vale para cualquier borrador y porque adentro de este formulario no habia testigo que la
        ' pudiera correr — ver el doc de `Borradores.RemapearSupervivientes`.
        Borradores.RemapearSupervivientes(_outfitDrafts, _leveledListDrafts, _armoDrafts, _armaDrafts,
                                          _mswpDrafts, _hdptDrafts, _txstDrafts, _flstDrafts,
                                          realGlobal, _fotosArmo, _fotosArma, _fotosMswp,
                                          _fotosOtft, _fotosLvli,
                                          _fotosHdpt, _fotosTxst, _fotosFlst)
        ' (4) Refresh the affected universes so the newly-real records surface in the editor: the outfit
        ' universe (OTFT/LVLI/ARMO items) and the skin-ARMO universe (so a promoted skin ARMO appears in the
        ' WNAM combo). BuildSkinArmoUniverse runs first (it scans the load order incl. the just-mounted plugin),
        ' then BuildOutfitUniverse.
        BuildSkinArmoUniverse()
        BuildOutfitUniverse()
    End Sub

    ''' <summary>Guarda como PNG el frame actual del mismo PreviewControl que usa el render principal.</summary>
    ''' <summary>Pone en el botón el nombre de lo que realmente se va a arrancar ("Launch F4SE",
    ''' "Launch Skyrim SE", …), que es lo que hace al botón game-aware para el usuario: sin esto tendría que
    ''' hacer clic para enterarse de si el script extender está puesto o no.
    ''' <para>Si no hay nada que lanzar el botón NO se deshabilita: queda con el rótulo genérico y el clic
    ''' muestra el <c>Problem</c>. Un botón gris no explica por qué está gris.</para></summary>
    Private Sub ApplyLaunchButtonCaptionForGame()
        Dim target = GamePathsResolver.ResolveLaunchTarget()
        If Not target.CanLaunch Then Return   ' queda el "▶ Launch game" del Designer
        ButtonLaunchGame.Text = $"▶ Launch {target.DisplayName}"
    End Sub

    ''' <summary>Arranca el juego, con el script extender primero. La cascada entera vive en
    ''' <see cref="GamePathsResolver.ResolveLaunchTarget"/> — acá sólo se ejecuta lo que aquélla eligió.
    '''
    ''' <para><b><c>UseShellExecute = False</c> es deliberado</b> y es lo contrario de lo que hace el botón
    ''' de Ko-fi. Con False el proceso nace de un <c>CreateProcess</c> hecho por ESTE proceso, así que es un
    ''' hijo directo de NPC Manager. Eso importa cuando la app se lanza desde MO2: <c>usvfs</c> engancha las
    ''' APIs de archivo del proceso y se propaga a los hijos, de modo que el juego ve el <c>Data</c> virtual
    ''' con los mods y el <c>Plugins.txt</c> del perfil — el mismo VFS del que ya sale el load order que
    ''' lee la app. Con True lo crearía el shell y la cadena deja de ser determinista.</para>
    '''
    ''' <para><b>Lo que esto NO puede evitar:</b> si Steam no está corriendo, los exes de Bethesda levantan
    ''' Steam y se relanzan a sí mismos como hijos de <c>steam.exe</c>. Ese proceso nuevo ya no cuelga de
    ''' acá y queda fuera del VFS ⇒ juego sin mods. Es el mismo motivo por el que las entradas de
    ''' <c>[customExecutables]</c> de MO2 tienen un campo <c>steamAppID</c>. No hay nada que la app pueda
    ''' hacer desde afuera: se avisa y listo.</para></summary>
    Private Sub ButtonLaunchGame_Click(sender As Object, e As EventArgs) Handles ButtonLaunchGame.Click
        Dim target = GamePathsResolver.ResolveLaunchTarget()
        If Not target.CanLaunch Then
            MessageBox.Show(target.Problem, "Launch game", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If

        Try
            System.Diagnostics.Process.Start(New System.Diagnostics.ProcessStartInfo(target.ExePath) With {
                .WorkingDirectory = target.WorkingDirectory,
                .UseShellExecute = False})
            Logger.LogLazy(Function() $"[LAUNCH] {target.ExePath} (scriptExtender={target.IsScriptExtender})")
        Catch ex As Exception
            Logger.LogLazy(Function() $"[LAUNCH] failed {target.ExePath}: {ex.GetType().Name}: {ex.Message}")
            MessageBox.Show($"Could not launch {target.DisplayName}.{Environment.NewLine}{Environment.NewLine}" &
                            $"{target.ExePath}{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                            "Launch game", MessageBoxButtons.OK, MessageBoxIcon.Warning)
        End Try
    End Sub

    ''' <summary>Abre la página de Ko-fi del autor en el navegador por defecto.
    ''' <para><c>UseShellExecute = True</c> NO es opcional acá: el proyecto es <c>net8.0-windows</c>, y en
    ''' .NET (Core) el default de <c>UseShellExecute</c> pasó a <c>False</c> — <c>Process.Start</c> con una
    ''' URL tira <see cref="System.ComponentModel.Win32Exception"/> en vez de abrir el navegador. Con True
    ''' lo resuelve el shell, que es quien sabe cuál es el navegador por defecto del usuario.</para>
    ''' <para>El catch no es mudo: un shell sin handler para <c>http</c>, o una política de empresa que
    ''' bloquee el <c>ShellExecute</c>, tienen que decirlo y mostrar la URL para que se pueda copiar. No hay
    ''' estado que revertir — es un botón de cortesía y no toca nada de la app.</para></summary>
    Private Sub ButtonKofi_Click(sender As Object, e As EventArgs) Handles ButtonKofi.Click
        Const KofiUrl As String = "https://ko-fi.com/manolov02"
        Try
            System.Diagnostics.Process.Start(New System.Diagnostics.ProcessStartInfo(KofiUrl) With {.UseShellExecute = True})
        Catch ex As Exception
            Logger.LogLazy(Function() $"[KOFI] could not open {KofiUrl}: {ex.GetType().Name}: {ex.Message}")
            MessageBox.Show($"Could not open the browser.{Environment.NewLine}{Environment.NewLine}{KofiUrl}",
                            "Ko-fi", MessageBoxButtons.OK, MessageBoxIcon.Information)
        End Try
    End Sub

    Private Sub ButtonScreenshot_Click(sender As Object, e As EventArgs) Handles ButtonScreenshot.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonScreenshot_Click")
        Dim preview = _renderHost?.PreviewCtl
        If preview Is Nothing OrElse preview.IsDisposed Then
            MessageBox.Show("The render preview is not available.", "Screenshot",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If

        Dim state = If(_renderHost.LastRenderedState, _renderHost.CurrentBaseState)
        Dim npcFormID As UInteger = If(state IsNot Nothing, state.RootNpcFormID, 0UI)
        Dim npc As NPC_Data = Nothing
        If npcFormID <> 0UI Then _ctx.NpcCache.TryGetValue(npcFormID, npc)
        Dim baseName = If(npc IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(npc.EditorID),
                          npc.EditorID, If(npcFormID <> 0UI, $"NPC_{npcFormID:X8}", "render"))
        For Each ch In IO.Path.GetInvalidFileNameChars()
            baseName = baseName.Replace(ch, "_"c)
        Next

        Using dlg As New SaveFileDialog With {
            .Title = "Save render screenshot",
            .Filter = "PNG image (*.png)|*.png",
            .InitialDirectory = If(String.IsNullOrEmpty(_dataPath), IO.Directory.GetCurrentDirectory(), _dataPath),
            .FileName = baseName & "_" & Date.Now.ToString("yyyyMMdd_HHmmss") & ".png",
            .OverwritePrompt = True,
            .AddExtension = True,
            .DefaultExt = "png"
        }
            If dlg.ShowDialog(Me) <> DialogResult.OK Then Return
            Dim fileName = dlg.FileName
            ' F9 (r3 rev-15): the capture is requested - it is read from the next complete frame (after the programs being built, the
            ' card shows meanwhile) and saved in its callback; no wait on the UI thread. The button stays disabled until it arrives.
            ButtonScreenshot.Enabled = False
            Dim r = preview.RequestCapture(
                Sub(bmp As Bitmap, why As String)
                    If Not ButtonScreenshot.IsDisposed Then ButtonScreenshot.Enabled = True
                    If why = "closed" Then Return
                    If bmp Is Nothing Then
                        MessageBox.Show(If(why Is Nothing, "Could not capture render preview.", "Error saving render screenshot: " & why), "Screenshot",
                                        MessageBoxButtons.OK, MessageBoxIcon.Error)
                        Return
                    End If
                    Try
                        bmp.Save(fileName, System.Drawing.Imaging.ImageFormat.Png)
                    Catch ex As Exception
                        MessageBox.Show("Error saving render screenshot: " & ex.Message, "Screenshot",
                                        MessageBoxButtons.OK, MessageBoxIcon.Error)
                    Finally
                        bmp.Dispose()
                    End Try
                End Sub)
            If r <> PreviewControl.CaptureRequestResult.Accepted Then
                ButtonScreenshot.Enabled = True
                If r = PreviewControl.CaptureRequestResult.Busy Then
                    MessageBox.Show("A capture of the preview is already in progress.", "Screenshot", MessageBoxButtons.OK, MessageBoxIcon.Information)
                End If
            End If
        End Using
    End Sub

    ''' <summary>Exporta la escena renderizada a un NIF multi-shape, cada shape visible ya con vértices en
    ''' world-pose. Filtra por el mismo flag que los toggles del preview: lo que se ve es lo que se exporta.
    ''' Usa <c>PerVertexSkinMatrix</c> directo (la matriz del render) y su traspuesta-inversa para normales.
    ''' <para>NO usar el bake de <c>SkinningHelper</c>: produce coordenadas de rebind (dan world-pose al
    ''' RE-skinearse), correcto para re-emitir con skinning intacto e INCORRECTO acá, que exporta sin skin.</para>
    ''' <para>Tras clonar, resetear el T/R/S local a identidad y quitar el skin: si no, el parent-baking
    ''' del camino unskinned vuelve a transformar vértices que ya son absolutos.</para></summary>
    Private Sub ButtonSaveSceneNif_Click(sender As Object, e As EventArgs) Handles ButtonSaveSceneNif.Click
        UniversoDeLaCarga.Tocado("MainForm.ButtonSaveSceneNif_Click")
        If _renderHost Is Nothing OrElse _renderHost.CurrentBaseState Is Nothing Then Return
        If _previewControl Is Nothing OrElse _previewControl.Model Is Nothing OrElse
           _previewControl.Model.meshes Is Nothing OrElse _previewControl.Model.meshes.Count = 0 Then
            MessageBox.Show("No rendered scene to export.", "NPC Model to NIF",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If

        Dim npcFormID = _renderHost.CurrentBaseState.RootNpcFormID
        Dim npc As NPC_Data = Nothing
        _ctx.NpcCache.TryGetValue(npcFormID, npc)

        ' Opciones ANTES del SaveFileDialog: si el usuario cancela acá no tiene sentido haberle pedido
        ' un nombre de archivo primero.
        Dim isSse As Boolean = (Config_App.Current IsNot Nothing AndAlso
                                Config_App.Current.Game = Config_App.Game_Enum.Skyrim)
        Dim exportOptions As SceneExportOptions
        Using dlgOpts As New ExportModelOptions_Form()
            ' El dato de "este NPC pliega" lo tiene el resolver del render: lo calculó por shape al
            ' componer los tints de la escena que está en pantalla. Recalcularlo acá sería una segunda
            ' copia del predicado.
            Dim npcFoldsOverlays As Boolean = (_faceTintResolver IsNot Nothing AndAlso
                                               _faceTintResolver.LastSseFoldWasMandatory)
            ' Bbox del modelo ya horneado, para que el diálogo pueda ofrecer un default editable para el
            ' locator del menú de carga. Sale de la MISMA función que usaría el export, así el número que
            ' el usuario ve es el que se escribe.
            ' Se manda ADEMÁS cómo remedirlo: un shape que todavía no pasó por el cómputo de oclusión no
            ' aporta vértices, y con el bbox vacío el diálogo se queda sin el slider de altura. Que lo
            ' pida cuando lo necesita en vez de arrastrar una sola foto.
            Dim measure As Func(Of SceneNifExporter.BakedBounds) =
                Function() SceneNifExporter.MeasureBakedBounds(_previewControl.Model.meshes)
            dlgOpts.Prepare(isSse, npcFoldsOverlays, measure(), measure)
            If dlgOpts.ShowDialog(Me) <> DialogResult.OK Then Return
            exportOptions = dlgOpts.Options
        End Using

        ' Plan de paths de la cara. Sin plugin de origen no se puede armar ningún path del bake, así
        ' que en ese caso el repunte se apaga solo en vez de escribir basura.
        Dim facePlan As FaceTexturePlan = Nothing
        If exportOptions.RepointFaceTextures Then
            Dim originPlugin = _ctx.PluginManager?.GetOriginatingPluginName(npcFormID)
            If Not String.IsNullOrEmpty(originPlugin) Then
                ' Igual que el pliegue: el dato lo tiene el resolver del render, que ya corrió el
                ' predicado del bake (HasFaceOverlayNormals) por shape sobre la escena en pantalla.
                facePlan = New FaceTexturePlan With {
                    .OriginPlugin = originPlugin,
                    .FaceGenLocalFormID = PluginManager.ToFaceGenLocalFormID(npcFormID),
                    .BakeEmitsFoldedNormal = (_faceTintResolver IsNot Nothing AndAlso
                                              _faceTintResolver.LastSseBakeEmitsFoldedNormal)
                }
            End If
        End If

        Dim defaultName = If(npc IsNot Nothing AndAlso Not String.IsNullOrEmpty(npc.EditorID),
                             npc.EditorID, $"NPC_{npcFormID:X8}") & ".nif"
        Dim defaultDir = _dataPath
        If String.IsNullOrEmpty(defaultDir) Then defaultDir = IO.Directory.GetCurrentDirectory()

        Dim outPath As String = Nothing
        Using dlg As New SaveFileDialog()
            dlg.Title = "Save NPC Model to NIF"
            dlg.Filter = "NIF (*.nif)|*.nif"
            dlg.InitialDirectory = defaultDir
            dlg.FileName = defaultName
            dlg.OverwritePrompt = True
            dlg.AddExtension = True
            dlg.DefaultExt = "nif"
            If dlg.ShowDialog(Me) <> DialogResult.OK Then Return
            outPath = dlg.FileName
        End Using

        ' Build/bake/serialize is pure export domain logic — see SceneNifExporter. The handler keeps
        ' only the SaveFileDialog + default-name plumbing (above) and the result MessageBoxes (below).
        Dim result = SceneNifExporter.Export(_previewControl.Model.meshes, outPath, exportOptions, facePlan)

        If result.ShapesWritten = 0 Then
            MessageBox.Show("No visible shapes were exported." & vbCrLf & result.FailureDetails,
                            "NPC Model to NIF", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If

        If result.SaveError IsNot Nothing Then
            MessageBox.Show($"Failed to write {outPath}: {result.SaveError}",
                            "NPC Model to NIF", MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return
        End If

        ' Sólo se informa lo que el usuario tiene que resolver: shapes que no se pudieron escribir.
        ' Un export limpio no da ninguna decisión, y un resumen largo para decir "no pasó nada"
        ' enseña a cerrar el cuadro sin leerlo — incluido el que sí traía un error.
        If result.ShapesFailed > 0 Then
            MessageBox.Show($"{result.ShapesFailed} shape{If(result.ShapesFailed = 1, "", "s")} failed:" & vbCrLf & result.FailureDetails,
                            "NPC Model to NIF", MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return
        End If

        ' Residuo del skin tone: el export salió bien igual (los shapes se escribieron), pero en esos el
        ' modelo NO va a matchear al preview, que es justo lo que la opción prometía. Silenciarlo sería
        ' venderle un "Export OK" a un archivo que no cumple.
        If result.SkinToneSkipped > 0 Then
            MessageBox.Show($"Export OK, but the skin tone was not written on {result.SkinToneSkipped} shape{If(result.SkinToneSkipped = 1, "", "s")}:" &
                            vbCrLf & result.SkinToneSkippedDetails,
                            "NPC Model to NIF", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If

        ' Mismo criterio que el residuo del skin tone: el NIF se escribió, pero el usuario pidió el
        ' locator del menú de carga y no está. Sin este cuadro se lo lleva creyendo que sí.
        If result.LoadScreenNodeError IsNot Nothing Then
            MessageBox.Show("Export OK, but " & result.LoadScreenNodeError,
                            "NPC Model to NIF", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If

        MessageBox.Show("Export OK", "NPC Model to NIF", MessageBoxButtons.OK, MessageBoxIcon.Information)
    End Sub

    ''' <summary>Phase 4a delegate: bake one NPC's FaceGen NIF + FaceCustomization textures to
    ''' loose files. UI-thread / GL-bound. Returns a <see cref="NpcFaceGenPacker.BakedNpcBundle"/>
    ''' identifying the loose so the orchestrator can batch them into one PackBatch call after the
    ''' whole bake loop. Never throws — failures surface via Success=False + FailureMessage.</summary>
    Private Async Function RunChargenBake(npcFormID As UInteger,
                                          anchorPluginPath As String,
                                          sourcePluginName As String,
                                          progress As IProgress(Of NpcOverrideSaver.SaveProgress)) As Task(Of (Success As Boolean, Skipped As Boolean, Bundle As NpcFaceGenPacker.BakedNpcBundle, FailureMessage As String, TexWarning As String))
        ReportSaveProgress(progress, "Baking CharGen NIF + textures…", "", False, 0, 0)

        ' LA IDENTIDAD DEL BAKE ES EL NPC QUE SE GUARDA, PUNTO — NO derivarla de
        ' `_renderHost.LastRenderedState.ModelSourceFormID`: ese campo es inerte en el render hoy
        ' (NpcStateFactory nunca lo cablea, siempre cae al root), pero si algún día se cablea dejaría una
        ' lectura del RENDER decidiendo dos cosas críticas: qué NPC se hornea y, vía
        ' GetOriginatingPluginName + ToFaceGenLocalFormID, LA RUTA DE SALIDA del FaceGeom y sus texturas —
        ' el bake de un NPC empezaría a escribir en la ruta de OTRO, en silencio.
        ' BuildCharGen es headless: resuelve la apariencia del record + overlay, sin estado del host.
        Dim bakeFormID As UInteger = npcFormID

        ' GL-bound bake (FaceTintCompositor GPU pipeline + GL.GetTexImage readback) — MUST stay on
        ' the UI thread, which owns the OpenGL context. Runs synchronously: no await has happened
        ' yet, so we are still on the UI thread the orchestrator called us from. Single Await
        ' Task.Yield at entry would already have yielded; placing it here keeps the function async.
        Await Task.Yield()
        Dim bakeResult As FaceGenBuilder.BuildResult
        Try
            ' `willBePacked` sigue lo que de verdad va a pasar con los archivos: True solo si el packer va a
            ' repackear los sueltos `_2` al BA2 con nombres canónicos (el NIF debe embeber esos canónicos).
            ' En LOOSE-ONLY no hay packer, nadie renombra: con True el NIF apuntaría a texturas que no existen.
            ' Solo muerde en DebugMode, que es justo el modo de una sesión de diagnóstico. Ver 40-bake-reglas-comunes.
            Dim willPack As Boolean = Not NPC_Config.IsLooseOnly(Config_App.Current.Game)
            ' WriteGPUSandboxOutput corre el GL (para el _2b) -> sync en el hilo UI (contexto GL; ya estamos
            ' en él tras el Yield), INDEPENDIENTE de DebugMode. Sin ese flag (output CPU-only, sin GL) -> bake
            ' en thread de fondo (Await Task.Run). Secuencial -> sin race entre NPCs.
            Dim fidL = bakeFormID
            ' ⛔ RONDA 20b (D2): la lectura se arma ACA, en el hilo de UI (tras el Yield seguimos en el), antes del Task.Run.
            Dim lecturaL = LecturaDeHorneado()
            If FaceGenBuilder.WriteGPUSandboxOutput Then
                bakeResult = FaceGenBuilder.BuildCharGen(fidL, _pluginManager, _resHeadParts, lecturaL, _appliedPresets,
                                                         _renderHost, AddressOf _materialResolver.ApplyShapeMaterialOverrides,
                                                         willBePacked:=willPack, lmSkinTemplateResolver:=AddressOf ResolveLmSkinTemplate)
            Else
                bakeResult = Await Task.Run(Function() FaceGenBuilder.BuildCharGen(fidL, _pluginManager, _resHeadParts, lecturaL, _appliedPresets,
                                                         _renderHost, AddressOf _materialResolver.ApplyShapeMaterialOverrides,
                                                         willBePacked:=willPack, lmSkinTemplateResolver:=AddressOf ResolveLmSkinTemplate))
            End If
        Catch ex As Exception
            Return (False, False, Nothing, $"CharGen bake failed: {ex.Message}", "")
        End Try

        If bakeResult.Skipped Then
            ' No FaceGen head parts (non-human race, etc.) → nothing to bake/pack. SKIP, not failure.
            Return (True, True, Nothing, "", "")
        End If
        If Not bakeResult.Success Then
            Return (False, False, Nothing, "CharGen bake failed", "")
        End If

        Dim originPlugin = _pluginManager.GetOriginatingPluginName(bakeFormID)
        ' ESL-aware local id (PluginManager.ToFaceGenLocalFormID): the packed FaceGen file name MUST match
        ' the engine's lookup name (FaceGenBuilder.ResolveFaceGenPath usa el mismo helper),
        ' so an ESL NPC bakes to "00000800", not "00032800" — otherwise the lookup misses the packed file.
        Dim formIdLow = PluginManager.ToFaceGenLocalFormID(bakeFormID)
        Logger.LogLazy(Function() $"[CHARGEN-ID] save npcFormID=0x{npcFormID:X8} bakeFormID=0x{bakeFormID:X8} → originPlugin='{originPlugin}' formIdLow=0x{formIdLow:X8}")

        Dim bundle As New NpcFaceGenPacker.BakedNpcBundle With {
            .OriginPlugin = originPlugin,
            .FormIdLow = formIdLow,
            .DebugSandbox = FaceGenBuilder.DebugMode,
            .ExtraLooseFiles = bakeResult.ExtraLooseFiles,
            .SalidasDeTexturaDeclaradas = bakeResult.SalidasDeTexturaDeclaradas,
            .DeclaracionDeSalidasPoblada = bakeResult.DeclaracionDeSalidasPoblada,
            .SalidasDeTexturaEscritas = bakeResult.SalidasDeTexturaEscritas
        }
        ' The NIF wrote (Success=True), but face-texture slots may have failed to encode/write. Surface the
        ' cause upward: the orchestrator adds it to the save summary + flips the icon to Warning, so the user
        ' sees WHY textures are missing instead of a silent "1 OK" followed by "0/1 packed, N unaccounted".
        Dim texWarn As String = ""
        If bakeResult.TextureSlotsFailed > 0 Then
            texWarn = $"{bakeResult.TextureSlotsFailed} texture output(s) failed — {bakeResult.TextureFailureDetail}"
        End If
        Return (True, False, bundle, "", texWarn)
    End Function

    ''' <summary>Phase 4b delegate: take the bundles collected from successful per-NPC bakes and
    ''' pack them into the BA2 set anchored to <paramref name="anchorPluginPath"/> in ONE batched
    ''' <see cref="NpcFaceGenPacker.PackBatch"/> call. Runs on a worker thread (Task.Run).
    '''
    ''' Honors the loose-only sentinel: when <see cref="NPC_Config.Ba2Version_FO4"/>=0, returns
    ''' a summary saying the bake outputs were left as loose and skips the pack entirely.
    ''' Never throws — pack failures surface via Success=False + Summary.</summary>
    Private Async Function RunChargenPackBatch(anchorPluginPath As String,
                                                bundles As IReadOnlyList(Of NpcFaceGenPacker.BakedNpcBundle),
                                                excludeEntries As IReadOnlyList(Of String),
                                                progress As IProgress(Of NpcOverrideSaver.SaveProgress)) As Task(Of (Summary As String, Success As Boolean))
        Dim hasBundles = bundles IsNot Nothing AndAlso bundles.Count > 0
        Dim hasExcludes = excludeEntries IsNot Nothing AndAlso excludeEntries.Count > 0
        ' Nothing to pack AND nothing to strip → no-op.
        If Not hasBundles AndAlso Not hasExcludes Then
            Return ("", True)
        End If
        Dim bundlesToPack As IReadOnlyList(Of NpcFaceGenPacker.BakedNpcBundle) =
            If(bundles, CType(New List(Of NpcFaceGenPacker.BakedNpcBundle)(), IReadOnlyList(Of NpcFaceGenPacker.BakedNpcBundle)))

        ' Capture config on the UI thread before going to the worker — same pattern the original
        ' RunChargenBakeAndPack used.
        Dim dataPath = _dataPath
        Dim game = Config_App.Current.Game
        Dim ba2Version = NPC_Config.Current.Ba2Version_FO4
        Dim excludeList As List(Of String) = If(hasExcludes, New List(Of String)(excludeEntries), Nothing)

        ' Loose-only sentinel: skip the pack. The 4 loose files per NPC stay on disk where the
        ' engine auto-discovers them at runtime. Matches the user's intent for the
        ' "None - Loose files" option in the SaveEsp BA2 version combo. (Mark-to-delete: there is no BA2 to
        ' strip in loose mode — the removed NPC's loose were already deleted by DeleteFaceGenLooseFiles.)
        If NPC_Config.IsLooseOnly(game) Then
            If Not hasBundles Then Return ("", True)
            Dim n = bundles.Count
            Return ($"Archive pack skipped — {n} NPC{If(n = 1, "", "s")} left as loose files (None - Loose mode).", True)
        End If

        Try
            Dim packResult = Await Task.Run(
                Function()
                    Return NpcFaceGenPacker.PackBatch(
                        anchorPluginPath, dataPath, game, ba2Version, bundlesToPack,
                        Sub(p As NpcFaceGenPacker.PackProgress)
                            Select Case p.Phase
                                Case NpcFaceGenPacker.PackPhase.BuildingBundle
                                    ReportSaveProgress(progress, "Compressing FaceGen bundles…", p.Detail, p.Max > 0, p.Max, p.Current)
                                Case NpcFaceGenPacker.PackPhase.WritingArchive
                                    ReportSaveProgress(progress, "Writing BA2 archive(s)…", p.Detail, False, 0, 0)
                                Case NpcFaceGenPacker.PackPhase.DeletingLoose
                                    ReportSaveProgress(progress, "Removing loose files…", p.Detail, p.Max > 0, p.Max, p.Current)
                                Case NpcFaceGenPacker.PackPhase.Done
                                    ReportSaveProgress(progress, "Done.", "", False, 0, 0)
                            End Select
                        End Sub,
                        excludeEntries:=excludeList)
                End Function)

            If Not packResult.Success Then
                Return ($"(CharGen baked OK but BA2 pack failed: {packResult.ErrorMessage})", False)
            End If

            ' Dedup across flushes: same archive path appears once per flush it was rewritten in.
            ' For the user-facing count we want the DISTINCT archive files touched, not the total
            ' write operations.
            Dim distinctWritten = packResult.WrittenArchives.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            Dim distinctSkipped = packResult.SkippedArchives.Distinct(StringComparer.OrdinalIgnoreCase).
                                      Where(Function(p) Not distinctWritten.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList()
            Dim wrote = distinctWritten.Count
            Dim skipped = distinctSkipped.Count
            Dim committed = packResult.BundlesCommitted
            Dim total = bundlesToPack.Count
            Dim flushes = packResult.FlushesCommitted
            Dim missingSources = packResult.MissingSources.Count
            Dim missingBundles = total - committed
            Dim summary As String

            ' Gate the wording on COMMITTED bundles, not on wrote/skipped archive counts. When 0
            ' bundles committed (all failed) but partial entries reached Pack, ArchivePackager can
            ' still report the existing archive as Skipped (byte-identical for whatever fragment
            ' made it through) — saying "BA2 unchanged" in that case is a half-truth that hides
            ' the failure. Branch order matters: success/unchanged use committed; failure uses
            ' missingBundles.
            If total = 0 Then
                ' Delete-only pack (mark-to-delete): no new bakes — only stripped removed NPCs' stale entries.
                summary = If(wrote > 0,
                             $"BA2 updated — stripped deleted NPC bake(s) from {wrote} archive{If(wrote = 1, "", "s")}.",
                             "BA2 unchanged — no deleted NPC bakes were present.")
            ElseIf committed = 0 Then
                summary = $"BA2 pack: 0/{total} NPC{If(total = 1, "", "s")} packed."
            ElseIf wrote = 0 AndAlso skipped > 0 Then
                ' Byte-identical: every entry of every committed bundle matched existing CRC32 →
                ' no rewrite, ArchivePackager reported the archives as Skipped.
                summary = $"BA2 unchanged ({committed}/{total} NPC{If(total = 1, "", "s")} already present byte-identical in {skipped} archive{If(skipped = 1, "", "s")})."
            Else
                ' At least one entry differed → archive(s) rewritten with the bundle entries
                ' replacing the prior CRC-mismatched ones, plus stream-copy of preserved entries.
                summary = $"Packed {committed}/{total} NPC{If(total = 1, "", "s")} into {wrote} BA2 archive{If(wrote = 1, "", "s")}" &
                          If(flushes > 1, $" ({flushes} flushes).", ".")
            End If
            If missingBundles > 0 Then
                ' Hard discrepancy: we baked N OK and only N - missingBundles fully landed in BA2.
                ' Además del conteo, se NOMBRAN los NPC afectados y el primer archivo que le falta a cada uno:
                ' el log por sí solo no alcanza (en Release no existe, Logger.Enabled=False), así que sin esto
                ' el usuario no tiene forma de saber a qué NPC volver. Se muestran los primeros 10, como el
                ' batch loose muestra 15.
                summary &= $" ⚠ {missingBundles} NPC{If(missingBundles = 1, "", "s")} failed to pack ({missingSources} file{If(missingSources = 1, "", "s")} unaccounted for)."
                If packResult.FailedBundles.Count > 0 Then
                    Dim shownFb = packResult.FailedBundles.Take(10).ToList()
                    summary &= vbCrLf & "      " & String.Join(vbCrLf & "      ", shownFb)
                    If packResult.FailedBundles.Count > shownFb.Count Then
                        summary &= vbCrLf & $"      … and {packResult.FailedBundles.Count - shownFb.Count} more."
                    End If
                End If
                ' Sus archivos sueltos NO se borraron (el bundle se descarta entero antes de empaquetar nada),
                ' así que volver a guardar reintenta sin tener que re-hornear.
                summary &= vbCrLf & "      (Those NPCs' loose files were kept, so the save can be retried.)"
            End If
            ' ⛔ EL AVISO DE REMONTE SE ANEXA, y NO convierte el resultado en fallo. `Success` significa
            ' "el archive en disco quedó bien"; un remonte fallido deja los bytes escritos y cargables por
            ' el juego, y sólo rompe la vista EN MEMORIA de esta sesión. Mezclarlo con el error del pack
            ' ponía Success=False sobre un pack correcto y hacía que el early-return de arriba se saltara
            ' TODO este bloque por NPC — el diagnóstico que el usuario necesita en el caso mixto.
            If packResult.RemountWarning <> "" Then summary &= vbCrLf & "      " & packResult.RemountWarning
            Return (summary, True)
        Catch ex As Exception
            ' Preserve the "never throws" contract — pack failures surface in the summary, not as a
            ' thrown exception that would mark the whole (already-written) save as failed.
            Return ($"(CharGen baked OK but BA2 pack failed: {ex.Message})", False)
        End Try
    End Function

    ''' <summary>Forward a save-pipeline progress update to the orchestrator's IProgress sink.
    ''' Wrapper exists so RunChargenBakeAndPack stays terse — every `progress.Report(New ...)`
    ''' call would otherwise need a 5-arg builder inline.</summary>
    Private Sub ReportSaveProgress(progress As IProgress(Of NpcOverrideSaver.SaveProgress),
                                   phase As String, detail As String,
                                   determinate As Boolean, max As Integer, current As Integer)
        If progress Is Nothing Then Return
        progress.Report(New NpcOverrideSaver.SaveProgress With {
            .Phase = phase,
            .Detail = detail,
            .Determinate = determinate,
            .Max = max,
            .Current = current
        })
    End Sub

    ''' <summary>Get the list of NPC_Manager auto-generated plugins. Uses a process-lifetime
    ''' in-memory cache (_autoGenPluginsCache) to avoid re-scanning Data\ on every Save dialog
    ''' open. The cache is populated on first call (lazy) and updated by the Save handler
    ''' (RegisterSavedPluginInCache / RefreshSavedPluginInCache) when a write succeeds, so
    ''' subsequent Save dialogs see the freshly-saved plugin without re-scanning.
    '''
    ''' Per-call work:
    '''   - target_npc_check: rebuild the ContainsTargetNpc flag for each cached plugin
    '''     (varies per call because the user might be saving a different NPC). Cheap: it's
    '''     just a Dictionary lookup against the records we already loaded once.</summary>
    Private Function ScanForAutoGeneratedPlugins(targetNpcFormID As UInteger) As List(Of SaveEsp_Form.ExistingPlugin)
        If _autoGenPluginsCache Is Nothing Then
            ' Fallback: cache wasn't seeded by Preflight (defensive — shouldn't normally happen).
            _autoGenPluginsCache = SaveEsp_Form.ScanAutoGeneratedPlugins(_dataPath, _pluginManager)
        End If

        ' Refresh the per-target-NPC flag without re-loading anything from disk. The cached
        ' entries store NpcFormIDs (built once at scan time); flipping the flag is a cheap
        ' lookup.
        For Each ep In _autoGenPluginsCache
            ep.ContainsTargetNpc = ep.NpcFormIDs IsNot Nothing AndAlso ep.NpcFormIDs.Contains(targetNpcFormID)
        Next
        Return _autoGenPluginsCache
    End Function

    ''' <summary>Slot 18 del NAM9 (VampireMorph) de un record, o Nothing si el record no lo trae.
    ''' UNA sola lectura para las DOS ramas de BuildPresetFromState: tenerla en una sola era el defecto —
    ''' el arreglo quedaba inerte justo en el camino con overlay, que es el normal.</summary>
    Private Shared Function VampireMorphFromNam9(raw As NPC_Data) As Single?
        Return SseNam9MorphMap.VampireMorphDe(raw?.Record.DeslizadoresDeCara())
    End Function


    ''' <summary>Add a newly-written plugin to the cache without re-scanning disk. Called by
    ''' the Save handler after a successful write of a NEW plugin.</summary>
    Private Sub RegisterSavedPluginInCache(savedPath As String, savedNpcFormIDs As IEnumerable(Of UInteger), isEsm As Boolean, isLight As Boolean)
        If _autoGenPluginsCache Is Nothing Then Return  ' Will be picked up at first scan.
        ' Avoid duplicates if the cache somehow already has it (defensive).
        For Each cached In _autoGenPluginsCache
            If String.Equals(cached.FullPath, savedPath, StringComparison.OrdinalIgnoreCase) Then
                Exit Sub
            End If
        Next
        ' `ids` YA son todos los NPC_ del archivo: SavedFormIDs = preservados + escritos, y el saver los
        ' resuelve a global uno por uno, asi que no hay filtrado que pueda achicar la cuenta. Coincide con el
        ' `npcTotal` del barrido de Data. Ver ExistingPlugin.NpcCount.
        Dim ids As New HashSet(Of UInteger)(savedNpcFormIDs)
        _autoGenPluginsCache.Add(New SaveEsp_Form.ExistingPlugin With {
            .FullPath = savedPath,
            .FileName = IO.Path.GetFileName(savedPath),
            .NpcCount = ids.Count,
            .NpcFormIDs = ids,
            .ContainsTargetNpc = False,
            .IsEsm = isEsm,
            .IsLight = isLight,
            .TranslatableEncoding = ComputeSavedTranslatableEncoding()
        })
    End Sub

    ''' <summary>The encoding a fresh disk re-scan would report for the plugin we just wrote.
    ''' Mirrors the writer's SNAM-tag rule: UTF-8 emits NO tag, so a re-scan sees Nothing;
    ''' any other code page emits &lt;cp:XXXX&gt;, so a re-scan sees that encoding. Without keeping
    ''' the cache in sync with this, the next Save dialog would auto-recommend the OLD encoding
    ''' (the value captured at the initial preflight scan), not the one just saved.</summary>
    Private Function ComputeSavedTranslatableEncoding() As System.Text.Encoding
        Dim enc = PluginEncodingSettings.Translatable
        If enc IsNot Nothing AndAlso enc.CodePage <> 65001 Then Return enc
        Return Nothing
    End Function

    ''' <summary>Update an existing cache entry after a successful write that targeted that
    ''' plugin (the user picked "Update existing"). Replaces NpcFormIDs/NpcCount + ESM/Light
    ''' flags with the freshly-written state so the next Save ESP dialog auto-populates the
    ''' Mark-as-master / Light checkboxes from this updated value, not the stale pre-save
    ''' snapshot.</summary>
    Private Sub RefreshSavedPluginInCache(savedPath As String, savedNpcFormIDs As IEnumerable(Of UInteger), isEsm As Boolean, isLight As Boolean)
        If _autoGenPluginsCache Is Nothing Then Return
        For Each cached In _autoGenPluginsCache
            If String.Equals(cached.FullPath, savedPath, StringComparison.OrdinalIgnoreCase) Then
                cached.NpcFormIDs = New HashSet(Of UInteger)(savedNpcFormIDs)
                ' Idem: NpcFormIDs post-save son todos los del archivo (preservados + escritos), no un
                ' subconjunto resuelto. Ver ExistingPlugin.NpcCount.
                cached.NpcCount = cached.NpcFormIDs.Count
                cached.IsEsm = isEsm
                cached.IsLight = isLight
                ' Sync the encoding to what we just wrote, so the next Save dialog auto-recommends
                ' the NEW encoding, not the stale pre-save value captured at preflight.
                cached.TranslatableEncoding = ComputeSavedTranslatableEncoding()
                Return
            End If
        Next
        ' Wasn't in cache (race condition / external edit). Treat as new.
        RegisterSavedPluginInCache(savedPath, savedNpcFormIDs, isEsm, isLight)
    End Sub

    ' Note: the scan implementation now lives in SaveEsp_Form.ScanAutoGeneratedPlugins
    ' (Shared). It is called once at startup from Preflight_Form to populate the cache,
    ' and only invoked here as a fallback if the cache wasn't seeded for some reason.

#End Region

End Class




























