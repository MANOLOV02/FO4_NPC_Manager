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

''' <summary>Pure stateless NPC template-flag helpers extracted from MainForm (no instance state,
''' no UI). Real separate class (NOT a partial). See 61-perf-mainform-split.</summary>
Friend NotInheritable Class NpcTemplateHelpers
    Private Sub New()
    End Sub

    ''' <summary>⛔⛔ Los bits de ACBS que el motor copia por categoria. MEDIDOS en los dos binarios.
    ''' <para>Aca habia tres constantes que su propio comentario declaraba sin medir — salian de *«the
    ''' historical FNV actor-template field categorization»* y decia que los demas bits *«remain
    ''' unclassified until measured»*. Ya estan medidos, con censo completo de toda operacion sobre
    ''' `[TESActorBaseData+8]` (= ACBS Flags u32, file offset 0) dentro de la funcion de copia.</para>
    ''' <para>⛔ El VALOR no vive aca: vive en el `.exe`. Estas constantes son la DECISION de la app, y
    ''' `BucketTraitsGate` las contradice leyendo el inmediato del binario en la direccion citada
    ''' (DECISION 38). Si alguna esta mal, el gate se pone ROJO — no hay que acordarse de nada.</para>
    ''' <para>⛔ Y la mascara de Base Data <b>NO es la misma en los dos juegos</b>: SSE tiene el bit 15
    ''' que FO4 no tiene, FO4 tiene el 23 que SSE no tiene. Por eso deja de poder ser una `Const`.</para></summary>
    Friend Const TraitsAcbsFlagsMask As UInteger = &H80001UI   ' SSE 0x1403C20DB + 0x1403C20F7 / FO4 0x1406582B4 + 0x1406582D1

    ''' <summary>Los bits de Stats que se copian TAL CUAL. ⛔ El `0x10` NO esta aca a proposito: no es
    ''' una mascara sino una REGLA — ver <see cref="AplicarReglaAutoCalc"/>.</summary>
    Friend Const StatsAcbsFlagsMaskPlana As UInteger = &H40080UI   ' SSE 0x1403C236E + 0x1403C243F / FO4 0x1406585DC + 0x14065867C

    ''' <summary>⛔ El bit *tiene sonidos propios* (FO4 lo nombra **Has Base Sound Data**). NO es un
    ''' bit copiable: es el TITULO DE PROPIEDAD del contenedor de sonidos, y lo prenden y apagan las
    ''' propias rutinas del canal — SSE `sub_1403C6250` / FO4 `sub_14065FC10` lo ponen (SSE `0x1403C6288` /
    ''' FO4 `0x14065FC3F`), `sub_14065FB60` lo apaga (`0x14065FBD7`). Por eso no esta en ninguna mascara:
    ''' se DERIVA de si el heredero termino con sonidos propios o compartidos.</summary>
    Friend Const AcbsBitSonidosPropios As UInteger = &H100UI

    ''' <summary>El bit que el motor DERIVA en vez de copiar, y el que decide esa derivacion.</summary>
    Friend Const AcbsBitAutoCalc As UInteger = &H10UI      ' SSE thunk 0x1403AFEFE / FO4 0x1406448FE
    Friend Const AcbsBitPcLevelMult As UInteger = &H80UI

    ''' <summary>⛔ La mascara de Base Data es un dato POR JUEGO. SSE `0x1403C208F and edx,0x10A84A`;
    ''' FO4 `0x140658235 and edx,0x90284A`. Coinciden en los bits 1, 3, 6, 11, 13 y 20; SSE suma el 15
    ''' y FO4 el 23.</summary>
    Friend Shared Function BaseDataAcbsFlagsMask(esSse As Boolean) As UInteger
        Return If(esSse, &H10A84AUI, &H90284AUI)
    End Function

    ''' <summary>⛔ Los bits que la MATERIALIZACION deriva, y que por lo tanto **no** se pueden pisar
    ''' con un valor de antes de materializar. Hoy es uno solo: el <c>0x100</c>, que sale de si el
    ''' heredero termino con sonidos propios o compartidos (ver <c>CopiarSonidos</c>).
    ''' <para>Existe porque el guardado escribia la palabra ENTERA del snapshot pre-materializacion y
    ''' se llevaba puesto el bit derivado, dejando un record donde el grupo de sonidos y su bit se
    ''' contradicen.</para></summary>
    Friend Const AcbsBitsDerivadosPorMaterializacion As UInteger = AcbsBitSonidosPropios

    ''' <summary>Todos los bits cuya categoria de plantilla esta MEDIDA.
    ''' <para>⚠️ Un bit que no este aca es un bit que el motor no copia con una MASCARA — pero eso ya
    ''' no quiere decir "editarlo es siempre seguro": el <c>0x100</c> no esta en ninguna mascara y aun
    ''' asi la materializacion lo DERIVA (ver <see cref="AcbsBitsDerivadosPorMaterializacion"/>). La
    ''' frase anterior decia lo contrario y era falsa desde que se materializa el canal de sonidos.</para></summary>
    Friend Shared Function ClassifiedAcbsFlagsMask(esSse As Boolean) As UInteger
        Return TraitsAcbsFlagsMask Or StatsAcbsFlagsMaskPlana Or AcbsBitAutoCalc Or BaseDataAcbsFlagsMask(esSse)
    End Function

    ''' <summary>⛔⛔ El bit `0x10` (Auto-calc stats) NO se copia con una mascara: el motor decide.
    ''' <para>Medido en los dos, por un par getter/setter <b>virtual</b> sobre `TESNPC` que un censo de
    ''' escrituras directas no ve — SSE slots `+0x1F0`/`+0x1F8` (`0x1403AFED0`/`0x1403AFEF0`), FO4
    ''' `+0x260`/`+0x268` (`0x1406448D0`/`0x1406448F0`):</para>
    ''' <code>
    ''' eax = flags DEL DESTINO ; shr 7 ; test al,1     &lt;- el bit 0x80 YA fusionado unas lineas antes
    ''' si esta puesto  -&gt; setter(dest, TRUE)            (forzado; el origen no participa)
    ''' si no           -&gt; setter(dest, getter(ORIGEN))
    ''' </code>
    ''' <para>Como el `0x80` se fusiona incondicionalmente antes, la condicion es identicamente
    ''' `origen.bit7`, asi que la ley se escribe como funcion pura del ORIGEN y <b>no depende del
    ''' orden</b>: no hay nada que enhebrar.</para>
    ''' <para>SSE `0x1403C23FB`-`0x1403C242A` · FO4 `0x140658651`-`0x14065866F`.</para></summary>
    Friend Shared Function AplicarReglaAutoCalc(actual As UInteger, origen As UInteger) As UInteger
        If (origen And AcbsBitPcLevelMult) <> 0UI Then Return actual Or AcbsBitAutoCalc
        Return (actual And Not AcbsBitAutoCalc) Or (origen And AcbsBitAutoCalc)
    End Function

    Public Shared Function HasTemplateFlag(flags As UShort, category As NPC_TemplateCategory) As Boolean
        Return (flags And MascaraDePlantilla(category)) <> 0US
    End Function

    ''' <summary>⛔⛔ LA MASCARA DEL BIT, EN UN SOLO LUGAR: `1 << categoria`.
    ''' <para>Existe porque escribir la mascara a mano ya produjo un verde FALSO: un caso sembraba el bit con
    ''' `flags Or CUInt(NPC_TemplateCategory.Traits)` y, como `Traits = 0`, eso es `Or 0` -- no encendia NADA.
    ''' El caso pasaba igual (en un juego por casualidad, en el otro con la ley revertida). El lector ya tenia
    ''' la mascara; le faltaba el hermano que la ESCRIBE.</para></summary>
    Public Shared Function MascaraDePlantilla(category As NPC_TemplateCategory) As UShort
        Return CUShort(1 << CInt(category))
    End Function

    ''' <summary>⛔ Prende o apaga el bit de una categoria. Devuelve las banderas nuevas -- no muta: quien
    ''' tenga el record decide si se lo escribe.</summary>
    Public Shared Function PonerBanderaDePlantilla(flags As UShort, category As NPC_TemplateCategory,
                                                  encendido As Boolean) As UShort
        Dim m = MascaraDePlantilla(category)
        Return If(encendido, CUShort(flags Or m), CUShort(flags And Not m))
    End Function

    ''' <summary>pre-S7 paso 6e (P6e-2; HerenciaAlDibujarGate G12-a2: a template pointer is read only in the declared seats): ONE hop, nothing
    ''' walked - whether the record's OWN template pointer names an LVLN: its TPLT (<paramref name="category"/> Nothing) or its TPTA of
    ''' <paramref name="category"/>. <c>NpcStateResolver.LegendariaOfrecida</c> asks it.</summary>
    Public Shared Function PunteroPropioEsLvln(npc As NPC_Data, category As NPC_TemplateCategory?, firma As Func(Of UInteger, String)) As Boolean
        Dim t = If(category.HasValue, npc.Record.ActorDePlantilla(category.Value), npc.Record.Plantilla())
        Return t <> 0UI AndAlso String.Equals(firma(t), "LVLN", StringComparison.Ordinal)
    End Function

    Public Shared Function ResolveTemplateSourceFormID(npc As NPC_Data, category As NPC_TemplateCategory) As UInteger
        Dim specificFormID = npc.Record.ActorDePlantilla(category)
        If specificFormID <> 0UI Then Return specificFormID

        Return npc.Record.Plantilla()
    End Function

    ''' <summary>⛔ WHAT THE RECORD CARRIES, NOT WHAT CAN COME OUT (pre-S7 paso 6c, rv-83; renamed from CollectLvlnLeafNpcFormIDs so the
    ''' name says it, rv31fo4\r5_lvln_ley.md §3.2): the DISTINCT NPC_ FormIDs of EVERY entry of an LVLN, recursing into nested LVLNs, with
    ''' no level, count, chance none or flag. Only for the questions about the record: the editor's tree (section 2), the population «in
    ''' the game» (some list carries it), the censuses. «What can come out» is the law (<c>LeveledListLaw.HojasPosibles</c>, with the level
    ''' of the question). Returns an empty list for a missing record or a non-LVLN signature.</summary>
    ''' <param name="abrirLvln">⛔ 1-oct-2026 (unificacion, rev-NM-09): de donde sale la LVLN ya parseada (la seccion 2 la
    ''' tiene en `_lvlnDataCache`). Nothing = se abre del record con <see cref="TryAbrirLvlnTolerante"/>. Es la MISMA lectura
    ''' tolerante: el cache de MainForm se llena con esa funcion y saltea las que no parsean.</param>
    Public Shared Function EntradasDelRegistro(lvlnFormID As UInteger, pluginManager As PluginManager,
                                                     Optional abrirLvln As Func(Of UInteger, Canon.ILvln) = Nothing) As List(Of UInteger)
        Dim leaves As New List(Of UInteger)
        If pluginManager Is Nothing OrElse lvlnFormID = 0UI Then Return leaves
        Dim seenLists As New HashSet(Of UInteger)
        Dim seenLeaves As New HashSet(Of UInteger)
        CollectLvlnLeavesRecursive(lvlnFormID, pluginManager, leaves, seenLeaves, seenLists, abrirLvln)
        Return leaves
    End Function

    ''' <summary>⛔⛔ LA POLITICA DE HOJA SIN PANTALLA. Es la MISMA rama final de <c>MainForm.ResolveLvlnPick_Friend</c> para un NPC
    ''' que no esta en pantalla, escrita UNA vez para los consumidores que no tienen pantalla (CLI, arneses, panel o filtro sin
    ''' MainForm). Con MainForm, la politica es <c>MainForm.HojaDeListaPara</c>, que cae exactamente aca cuando el NPC no es el del
    ''' preview.
    ''' <para>pre-S7 paso 6d (rv-83, plan «6d»): la PRIMERA hoja que la ley puede dar con List level 1 (decision del usuario del 5-dic:
    ''' List level 1, Player level 1, Normal), en el orden de recorrido del archivo (<c>LeveledListLaw.PrimeraHoja</c>); si la lista no
    ''' puede dar ningun NPC con ese nivel, lo que pone el spawn (FO4 el objeto por defecto, 0x140309F2E; SSE 0, «sin actor»,
    ''' 0x1401DCEE0: la cadena sigue con el ultimo eslabon resuelto). Antes era `leaves(0)` de TODAS las entradas del registro (la regla
    ''' de la app del 14-sep, punto 10), que ofrecia hojas que el juego no da con nivel 1 (rv31fo4\r6_bake_sin_pantalla.tsv).</para>
    ''' <para>Con la firma de la hoja (ranura, lista) -> hoja (rev6-09): sin pantalla no hay eleccion de vista, asi que la ranura no
    ''' cambia la respuesta: la misma hoja para toda ranura (plan «6.0.2 (a)», «sin pantalla, `HojaSinPantalla` da la primera de
    ''' `HojasPosibles(lista, 1)` para toda ranura»).</para>
    ''' <para>Una instancia de la ley por politica (su memo de conjuntos vive lo que vive el delegado).</para></summary>
    Public Shared Function HojaSinPantalla(pluginManager As PluginManager) As Func(Of NPC_TemplateCategory, UInteger, UInteger)
        If pluginManager Is Nothing Then Return Function(ranura As NPC_TemplateCategory, lista As UInteger) 0UI
        Dim ley As New LeveledListLaw(pluginManager, LeveledListLaw.JuegoDeLaSesion(), 1)
        Return Function(ranura As NPC_TemplateCategory, lista As UInteger) As UInteger
                   If lista = 0UI Then Return 0UI
                   Return ley.PrimeraHoja(lista)
               End Function
    End Function

    ''' <summary>⛔ RONDA 3 (T2): la fuente de una categoria SIN PANTALLA, tal como la resuelve la CLI
    ''' (`FO4_FaceTint_CLI --facegengate`): el propio NPC si no hereda la categoria o si la sede no la resuelve; si no,
    ''' la fuente de <see cref="NpcTemplateMaterializer.ResolverCadena"/> con <see cref="HojaSinPantalla"/>. Extraida
    ''' de la CLI para que un gate la pueda medir.
    ''' <para>⛔ RONDA 11 (aud-08): la extraccion no cambio la conducta de la ronda 2, pero la CLI SI cambio de conducta
    ''' respecto de su caminante original (punto 11, unificacion): antes, ante un puntero a una LVLN (u otro no-NPC_) se
    ''' quedaba con el ultimo eslabon leido; ahora una cadena que atraviesa una lista resuelve por la hoja
    ''' <c>leaves(0)</c> (y en FO4, con puntero 0 o record inexistente/ilegible, la ley del bucket anterior, punto
    ''' 8-acotado).</para></summary>
    Public Shared Function FuenteSinPantalla(npc As NPC_Data, category As NPC_TemplateCategory,
                                             getParsedNpc As Func(Of UInteger, NPC_Data),
                                             pluginManager As PluginManager) As NPC_Data
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return npc
        If Not HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, category) Then Return npc
        Dim cadena = NpcTemplateMaterializer.ResolverCadena(npc, category, getParsedNpc,
                                                            HojaSinPantalla(pluginManager),
                                                            FirmaDeRecord(pluginManager))
        Return If(cadena.Source, npc)
    End Function

    ''' <summary>pre-S7 paso 6b (moved here in 6d so the bake without a screen walks it too, rv-82): the list in which the chain of slot
    ''' <paramref name="c"/> of <paramref name="npc"/> ends (0x14030A660 link by link: the slot's pointer TPTA[c] or TPLT while the link has
    ''' the bit), or 0. Walked by the one seat of the chain (<see cref="NpcTemplateMaterializer.ResolverCadena"/>) with a leaf policy that
    ''' only NOTES the first list asked by slot <paramref name="c"/> and stops there: no leaf is drawn, and the previous-bucket law (FO4,
    ''' point 8) reads nothing (it reads the slots' leaves after the draw).</summary>
    Public Shared Function ListaDeRanura(npc As NPC_Data, c As NPC_TemplateCategory, getParsedNpc As Func(Of UInteger, NPC_Data),
                                         pm As PluginManager) As UInteger
        Dim lista As UInteger = 0UI
        Dim firma = FirmaDeRecord(pm)
        NpcTemplateMaterializer.ResolverCadena(npc, c, getParsedNpc,
                                               Function(b As NPC_TemplateCategory, fid As UInteger) As UInteger
                                                   If b = c AndAlso lista = 0UI AndAlso String.Equals(firma(fid), "LVLN", StringComparison.Ordinal) Then lista = fid
                                                   Return 0UI
                                               End Function,
                                               firma)
        Return lista
    End Function

    ''' <summary>pre-S7 paso 6d (rv-82, rv6-09): the leaf of each slot of <paramref name="raiz"/> under a leaf policy (slot, list) -> leaf:
    ''' every slot the root inherits whose chain asks a list (<see cref="ListaDeRanura"/>) maps to (list, the policy's leaf). The bake
    ''' without a screen fills its state with it (HojaSinPantalla), and a harness builds a per-slot anchor with it.</summary>
    Public Shared Function HojasPorRanuraDe(raiz As NPC_Data, politica As Func(Of NPC_TemplateCategory, UInteger, UInteger),
                                            getParsedNpc As Func(Of UInteger, NPC_Data),
                                            pm As PluginManager) As Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))
        Dim d As New Dictionary(Of Integer, (Lista As UInteger, Hoja As UInteger))
        If raiz Is Nothing OrElse raiz.Record Is Nothing Then Return d
        For c = 0 To 12
            Dim cat = CType(c, NPC_TemplateCategory)
            If Not HasTemplateFlag(raiz.Record.ConfigurationTemplateFlags, cat) Then Continue For
            Dim lista = ListaDeRanura(raiz, cat, getParsedNpc, pm)
            If lista = 0UI Then Continue For
            d(c) = (lista, politica(cat, lista))
        Next
        Return d
    End Function

    ''' <summary>pre-S7 paso 6a (moved here in 6d, rv-82): the path of leveled lists from <paramref name="lista"/> to the FIRST appearance of
    ''' <paramref name="hoja"/> in a depth-first walk of the entries in the file's order (the outermost first): the lists whose LLKC the
    ''' calculation adds to the selector's context (0x140319310 -> 0x140316CD0). Empty if the leaf is not under the list.</summary>
    ''' <param name="abrirLvln">Where an LVLN already parsed comes from (MainForm's cache); Nothing = opened from the record.</param>
    Public Shared Function CaminoHasta(lista As UInteger, hoja As UInteger, pm As PluginManager, abrirLvln As Func(Of UInteger, Canon.ILvln),
                                       vistas As HashSet(Of UInteger)) As List(Of UInteger)
        If lista = 0UI OrElse Not vistas.Add(lista) Then Return New List(Of UInteger)()
        Dim lvln As Canon.ILvln = If(abrirLvln Is Nothing, Nothing, abrirLvln(lista))
        If lvln Is Nothing Then
            Dim rec = pm.GetRecord(lista)
            If rec Is Nothing OrElse rec.Header.Signature <> "LVLN" Then Return New List(Of UInteger)()
            lvln = TryAbrirLvlnTolerante(rec, pm)
        End If
        If lvln Is Nothing Then Return New List(Of UInteger)()
        For Each e In lvln.LeveledListEntries
            If e.LeveledListEntryNPC = hoja Then Return New List(Of UInteger) From {lista}
            Dim r = pm.GetRecord(e.LeveledListEntryNPC)
            If r IsNot Nothing AndAlso r.Header.Signature = "LVLN" Then
                Dim sub_ = CaminoHasta(e.LeveledListEntryNPC, hoja, pm, abrirLvln, vistas)
                If sub_.Count > 0 Then sub_.Insert(0, lista) : Return sub_
            End If
        Next
        Return New List(Of UInteger)()
    End Function

    ''' <summary>FormID -> firma del record ("NPC_", "LVLN", ...) o Nothing si no existe en el orden de carga. La
    ''' necesita la sede de cadena para separar un puntero a LISTA (se resuelve por hoja) de uno ILEGIBLE (FO4: origen
    ''' del bucket anterior, DECISIONES 8-acotado).</summary>
    Public Shared Function FirmaDeRecord(pluginManager As PluginManager) As Func(Of UInteger, String)
        Return Function(fid As UInteger) As String
                   If pluginManager Is Nothing OrElse fid = 0UI Then Return Nothing
                   Dim rec = pluginManager.GetRecord(fid)
                   Return If(rec Is Nothing, Nothing, rec.Header.Signature)
               End Function
    End Function

    Private Shared Sub CollectLvlnLeavesRecursive(lvlnFormID As UInteger, pluginManager As PluginManager,
                                                  leaves As List(Of UInteger), seenLeaves As HashSet(Of UInteger),
                                                  seenLists As HashSet(Of UInteger), abrirLvln As Func(Of UInteger, Canon.ILvln))
        ' seenLists guards nested-LVLN cycles; without it a self-referencing list recurses forever.
        If Not seenLists.Add(lvlnFormID) Then Return
        Dim rec = pluginManager.GetRecord(lvlnFormID)
        If rec Is Nothing OrElse rec.Header.Signature <> "LVLN" Then Return
        ' Tolerante: lo consume el editor y el apply del Save; un LVLN roto no puede reventar ahi.
        Dim lvln = If(abrirLvln Is Nothing, TryAbrirLvlnTolerante(rec, pluginManager), abrirLvln(lvlnFormID))
        If lvln Is Nothing Then Return
        For Each entry In lvln.LeveledListEntries
            If entry.LeveledListEntryNPC = 0UI Then Continue For
            Dim entryRec = pluginManager.GetRecord(entry.LeveledListEntryNPC)
            If entryRec Is Nothing Then Continue For
            Select Case entryRec.Header.Signature
                Case "NPC_"
                    If seenLeaves.Add(entry.LeveledListEntryNPC) Then leaves.Add(entry.LeveledListEntryNPC)
                Case "LVLN"
                    CollectLvlnLeavesRecursive(entry.LeveledListEntryNPC, pluginManager, leaves, seenLeaves, seenLists, abrirLvln)
            End Select
        Next
    End Sub

    ''' <summary>Envoltorio TOLERANTE de Canon.CanonRecords.Lvln: reemplaza a RecordParsers.TryParseLVLN
    ''' para los caminos de lectura/display (ver el comentario original en RecordParsers.vb sobre por
    ''' que la tolerancia va centralizada en un solo lugar y no repetida Try por Try en cada llamador).
    ''' Publico porque MainForm/NpcStateResolver/NpcOverrideSaver comparten el mismo contrato.</summary>
    Public Shared Function TryAbrirLvlnTolerante(rec As PluginRecord, pluginManager As PluginManager) As Canon.ILvln
        Try
            Return Canon.CanonRecords.Lvln(rec, pluginManager)
        Catch ex As Exception
            Logger.LogLazy(Function() $"[LVLN] {rec.SourcePluginName}:{rec.Header.FormID:X8} no parsea " &
                                      $"({ex.GetType().Name}: {ex.Message}); se saltea.")
            Return Nothing
        End Try
    End Function

    ''' <summary>True if this NPC inherits its visual appearance (Traits or ModelAnimation) from any template.
    ''' Such NPCs are generic — their look is defined by the template chain, not by themselves.</summary>
    Public Shared Function NpcInheritsVisualAppearance(npc As NPC_Data) As Boolean
        If npc Is Nothing Then Return False
        ' UNA lectura del campo, no tres. Lo llama el filtro de categorías por cada NPC y en cada
        ' repoblado del árbol, o sea una vez por tecla del buscador.
        Dim flags = npc.Record.ConfigurationTemplateFlags
        If flags = 0US Then Return False
        Return HasTemplateFlag(flags, NPC_TemplateCategory.Traits) OrElse
               HasTemplateFlag(flags, NPC_TemplateCategory.ModelAnimation)
    End Function

End Class
