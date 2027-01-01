Imports FO4_Base_Library
Imports FO4_Base_Library.Canon.CanonInterpretacion

''' <summary>Hace que un NPC que hereda por plantilla PASE A SER DUENIO de una categoria de template-flag, para
''' que una edicion en esa categoria sobreviva in-game en vez de que la pise la resolucion de plantillas.
''' <para>POR QUE (RE verificado sobre el motor, ver 40-bake-reglas-comunes): al resolver el NPC, el motor corre
''' <c>CopyFromTemplate</c> y, por cada categoria cuyo flag Use-X esta puesto, copia los campos de la PLANTILLA
''' POR ENCIMA de los propios del NPC: gana la plantilla, por categoria, sin merge aditivo. Con el flag en claro
''' la copia se saltea y se usan los campos propios. Asi que para volver una categoria editable hay que hacer las
''' DOS cosas: bajar su bit Use-X Y escribir los valores resueltos de la cadena en el record del NPC - si no,
''' bajar el flag dejaria esos campos vacios y rompeia el aspecto.</para>
''' <para>USO: el caller ordena MATERIALIZAR, BAJAR EL FLAG y despues APLICAR LA EDICION. Es OPT-IN y no toca el
''' camino normal de guardado; un NPC que no hereda la categoria vuelve intacto.</para>
''' <para>⛔ LA INVARIANTE QUE MANTIENE ESTO HONESTO: todo campo que lleve <see cref="MainForm.TraitsState"/>
''' tiene que materializarse aca. Ese state ES el modelo de la app de "lo que aporta la cadena de Traits", asi que
''' un campo presente alla y ausente aca se pierde EN SILENCIO apenas se baja el bit, y el sintoma aparece recien
''' al renderizar, hornear o guardar. FTST, QNAM y APPR fueron exactamente ese agujero (medido: 52 NPCs de SSE
''' perdian un valor real, 0 en FO4 - latente, no ausente). Al agregar un campo a TraitsState, agregarlo aca en el
''' MISMO commit.</para>
''' <para>Las categorias soportadas se materializan completas; una categoria no soportada falla cerrada y
''' conserva su flag de herencia.</para>
''' <para>⛔ Aca vivia `UnmodeledTraitsFields = {"Alignment", "Weapon List"}`, un "TODO visible" de campos de
''' Traits sin modelar. Era RANCIO: ninguno de los dos es campo del `NPC_` en ninguno de los dos esquemas
''' (`WbSchemaGen_FO4` / `WbSchemaGen_TES5`: los dos nombres solo aparecen adentro de parametros de
''' condicion/efecto de otros records), asi que no habia nada que materializar, y no tenia un solo
''' consumidor. Borrado por decision del usuario (14-sep, punto 18).</para></summary>
Friend NotInheritable Class NpcTemplateMaterializer

    Private Sub New()
    End Sub

    ' ⛔ Aca vivia `MaxChainDepth = 32`, un tope de profundidad sin cita («the engine's walk has a cycle
    ' check; ours bounds the depth» -- el motor NO tiene guarda de ciclo: crashea). El conjunto de vistos de
    ' `ResolverCadena` ya corta el unico caso en que una cadena no termina, que es el ciclo.
    ''' <summary>Make <paramref name="npc"/> own <paramref name="category"/>: materialize the resolved
    ''' template-chain values for that category into the NPC's own fields, then clear the Use-X flag bit.
    ''' No-op (returns False) when the NPC does not inherit the category (flag already clear) — its own
    ''' data already wins. Mutates <paramref name="npc"/> in place.</summary>
    ''' <param name="getParsedNpc">Resolver: FormID → parsed <see cref="NPC_Data"/> (Nothing if absent).
    ''' Decoupled from PluginManager so this stays unit-testable.</param>
    ''' <param name="resolveLvlnPick">Optional: (slot, LVLN FormID) → the leaf NPC_ FormID to PIN this actor to (pre-S7 paso 6d, rv6-09).
    ''' Only consulted for Traits, and only when the chain hits a record <paramref name="getParsedNpc"/>
    ''' can't return — i.e. a leveled list. Pinning one leaf is the WHOLE POINT of the editor: a generic
    ''' actor is being turned into a concrete one, and the engine's per-spawn re-roll is exactly what the
    ''' user is choosing to replace. The caller decides WHICH leaf (MainForm hands back the one currently
    ''' being previewed, so the NPC the user edits is the NPC they were looking at). Nothing (CLI / probes)
    ''' leaves the chain unresolvable.</param>
    ''' <returns>What actually happened — see <see cref="MaterializeOutcome"/>.</returns>
    ''' <summary>Hace propia una categoria a partir de una resolucion YA HECHA.
    ''' <para>⛔ La cadena NO se resuelve aca: se resuelve UNA vez, en la sede del desprendimiento, y
    ''' viaja congelada. Volver a resolverla al guardar daria otra respuesta si el arbol cambio entre
    ''' medio, y esa segunda respuesta no la eligio nadie.</para>
    ''' <para>⛔ SE CONSERVA la guarda de bandera: es la que devuelve `NotInheriting` y la que hace que
    ''' los llamadores no necesiten guarda propia para un NPC que no hereda.</para>
    ''' <para>⛔ `skipOverlayOwned` ya no existe. Antes el overlay se estampaba ANTES de materializar,
    ''' asi que habia que saltear lo que el overlay habia puesto — con un booleano GRUESO por NPC: un
    ''' overlay de solo CUERPO hacia saltear TODA la cara. Ahora se materializa primero y el overlay
    ''' se estampa despues, asi que gana por llegar ultimo, campo por campo.</para></summary>
    ''' <param name="soloCopiar">True = copiar el bucket y NADA MAS: no baja el bit ni loguea.
    ''' <para>⛔⛔ Es lo que necesita LA BASE DEL DIBUJO. La sombra de un heredero es «su propio record con
    ''' los campos que el bit 0 copia, traidos de la plantilla», o sea EXACTAMENTE esta copia — pero dibujar no
    ''' desprende a nadie: si bajara el bit, el panel de Record Details mostraria al NPC como si no heredara y
    ''' el log `[TPLT-MATERIALIZE]` se dispararia en cada repintado.</para>
    ''' <para>⛔ Va como PARAMETRO y no como funcion aparte a proposito: asi la ley del bucket sigue teniendo
    ''' UN solo cuerpo. Dos funciones serian dos listas de campos que mantener iguales.</para></param>
    Friend Shared Function MakeCategoryOwn(npc As NPC_Data,
                                           category As NPC_TemplateCategory,
                                           resolution As TraitsResolution,
                                           Optional soloCopiar As Boolean = False) As MaterializeOutcome
        If npc Is Nothing OrElse Not NpcTemplateHelpers.HasTemplateFlag(
               npc.Record.ConfigurationTemplateFlags, category) Then Return MaterializeOutcome.NotInheriting

        Select Case resolution.Outcome
            Case MaterializeOutcome.Materialized, MaterializeOutcome.MaterializedFromLeveledPick
                Select Case category
                    Case NPC_TemplateCategory.Traits
                        MaterializeTraits(npc, resolution.Source)
                    Case NPC_TemplateCategory.BaseData
                        MaterializeBaseData(npc, resolution.Source)
                    Case NPC_TemplateCategory.Stats
                        MaterializeStats(npc, resolution.Source)
                    Case NPC_TemplateCategory.AIData
                        MaterializeAIData(npc, resolution.Source)
                    Case NPC_TemplateCategory.DefaultPackageList
                        MaterializeDefPackList(npc, resolution.Source)
                    Case NPC_TemplateCategory.AttackData
                        MaterializeAttackData(npc, resolution.Source)
                    Case NPC_TemplateCategory.Keywords
                        npc.Record.PonerPalabrasClave(resolution.Source.Record.PalabrasClave())
                    Case NPC_TemplateCategory.Factions
                        npc.Record.PonerFacciones(resolution.Source.Record.Factions)
                        ' ⛔ CRIF viaja con el array de facciones bajo el bit 2, en los dos motores:
                        ' SSE 0x1403C2478/0x1403C247F (+0x230), FO4 0x1406586E9/0x1406586F0 (+0x2C8).
                        ' El handler que lo nombra es SSE 0x1403BC9D1 / FO4 0x14064FA28.
                        CopiarReferencia(npc.Record, resolution.Source.Record.CrimeFactionPresente,
                                         resolution.Source.Record.CrimeFaction, "CRIF",
                                         Sub(v) npc.Record.CrimeFaction = v)
                    Case NPC_TemplateCategory.Inventory
                        npc.Record.PonerInventario(resolution.Source.Record.Items)
                        ' ⛔ Este bucket no es solo `CNTO`: el motor le copia tambien los dos atuendos,
                        ' el byte de *geared up weapons* del DNAM y, en FO4, el soporte de servoarmadura.
                        ' Citas: SSE 0x1403C2022 (+0x218 DOFT), 0x1403C2030 (+0x220 SOFT),
                        ' 0x1403C203E (+0x241); FO4 0x14065818D (+0x2A8 PFRN), 0x14065819B (+0x2B0 DOFT),
                        ' 0x1406581A9 (+0x2B8 SOFT), 0x1406581B7 (+0x23E).
                        CopiarReferencia(npc.Record, resolution.Source.Record.DefaultOutfitPresente,
                                         resolution.Source.Record.DefaultOutfit, "DOFT",
                                         Sub(v) npc.Record.DefaultOutfit = v)
                        CopiarReferencia(npc.Record, resolution.Source.Record.SleepingOutfitPresente,
                                         resolution.Source.Record.SleepingOutfit, "SOFT",
                                         Sub(v) npc.Record.SleepingOutfit = v)
                        CopiarArmasListas(npc.Record, resolution.Source.Record)
                        Dim invF4 = TryCast(npc.Record, Canon.NpcFO4)
                        Dim invSrcF4 = TryCast(resolution.Source.Record, Canon.NpcFO4)
                        If invF4 IsNot Nothing AndAlso invSrcF4 IsNot Nothing Then
                            CopiarReferencia(invF4, invSrcF4.PowerArmorStandPresente, invSrcF4.PowerArmorStand,
                                             "PFRN", Sub(v) invF4.PowerArmorStand = v)
                        End If
                    Case NPC_TemplateCategory.SpellList
                        npc.Record.PonerEfectosDeActor(resolution.Source.Record.EfectosDeActor())
                        ' ⛔ Los PERKS viajan por ESTE bucket, no por uno propio. SSE 0x1403C24C3 ->
                        ' sub_1401DB120 sobre TESNPC+0x138; FO4 0x14065875A -> sub_1403075B0 sobre
                        ' TESNPC+0x188 — el mismo campo que escribe el handler de PRKZ.
                        ' ⭐ `PRKR` no tiene handler propio en ninguno de los dos: lo consume entero el de
                        ' `PRKZ`, igual que `KWDA` lo consume `KSIZ`. Por eso `PRKR` da cero como literal.
                        ' ⚠️ Sin esto, materializar Spell List bajaba el bit y el heredero se quedaba con
                        ' SUS perks donde el motor le habria puesto los de la plantilla.
                        npc.Record.PonerVentajas(resolution.Source.Record.Perks)
                End Select
                ' ⛔ `soloCopiar` = LA BASE DEL DIBUJO: copia el bucket y se va. Dibujar no desprende,
                ' asi que no baja el bit ni loguea. Ver el parametro.
                If soloCopiar Then Return resolution.Outcome
                ClearFlagBit(npc, category)
                If resolution.Outcome = MaterializeOutcome.MaterializedFromLeveledPick Then
                    ' Worth a line in the log: the actor's look is now PINNED to one leaf of a list the game
                    ' used to re-roll, so "why does this NPC always look like X now" has a traceable answer.
                    Logger.LogLazy(Function() $"[TPLT-MATERIALIZE] NPC 0x{resolution.LogFormID:X8} '{resolution.LogEditorId}': " &
                                              $"Use-{category} came from a leveled list — pinned to leaf {resolution.LogReason}. " &
                                              "The actor no longer re-rolls its template at spawn.")
                End If

            Case MaterializeOutcome.NoSourceToLose
                ' ⛔ La base del dibujo tampoco baja el bit aca. Hoy no llega -- `BaseDeDibujo` sale
                ' antes cuando no hay terminal-- pero dejarlo sin guarda seria un hueco esperando un llamador.
                If soloCopiar Then Return resolution.Outcome
                ' Flag set but the chain has no template at all (TPLT and TPTA both 0). The engine's
                ' CopyFromTemplate has nothing to copy either, so the NPC's own data already wins in game and
                ' clearing the bit is a semantic no-op — safe, and it makes the record self-consistent.
                ClearFlagBit(npc, category)

            Case Else   ' Unresolvable
                ' THE FLAG STAYS SET. ⛔ La lista de casos que estaba escrita aca quedo RANCIA: «un
                ' record de origen ilegible o una lista sin hojas» ya NO llegan aca a profundidad >= 1 --
                ' desde rev-32/rev-40 esos son punteros muertos y la fuente pasa a ser el ultimo eslabon
                ' resuelto. Lo que llega aca hoy es: el fallo a profundidad CERO (el propio NPC, donde no se
                ' resolvio nada) y el CICLO. Los dos coinciden con lo que hace el render.
                ' Es el caso genuinamente vacio: no hay NADA que copiar, asi que bajar el bit tiraria al NPC
                ' a sus propios Traits (normalmente VACIOS) y la cara colapsaria al default de la raza. Cuenta
                ' MEDIDA del propio record con cero partes de cabeza: FO4 904 / SSE 1294 de la poblacion
                ' MEASURED occurrences of THIS branch in both vanilla load orders: 0.
                Logger.LogLazy(Function() $"[TPLT-MATERIALIZE] NPC 0x{resolution.LogFormID:X8} '{resolution.LogEditorId}': " &
                                          $"Use-{category} could not be resolved ({resolution.LogReason}) => flag LEFT SET; " &
                                          "inheritance preserved.")
        End Select

        Return resolution.Outcome
    End Function

    ''' <summary>Resolve and validate a category without copying fields or clearing its template bit.</summary>
    Friend Shared Function ProbeCategoryOwn(npc As NPC_Data,
                                            category As NPC_TemplateCategory,
                                            getParsedNpc As Func(Of UInteger, NPC_Data),
                                            resolveLvlnPick As Func(Of NPC_TemplateCategory, UInteger, UInteger),
                                            firmaDe As Func(Of UInteger, String),
                                            Optional plantillaDeLaRaiz As UInteger = 0UI) As TraitsResolution
        If npc Is Nothing OrElse Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, category) Then
            Return New TraitsResolution With {.Outcome = MaterializeOutcome.NotInheriting}
        End If

        Select Case category
            Case NPC_TemplateCategory.Traits, NPC_TemplateCategory.BaseData, NPC_TemplateCategory.Stats,
                 NPC_TemplateCategory.Keywords, NPC_TemplateCategory.Factions, NPC_TemplateCategory.Inventory,
                 NPC_TemplateCategory.SpellList, NPC_TemplateCategory.AIData,
                 NPC_TemplateCategory.DefaultPackageList, NPC_TemplateCategory.AttackData
                Return ResolverCadena(npc, category, getParsedNpc, resolveLvlnPick, firmaDe, plantillaDeLaRaiz)
            Case Else
                Return New TraitsResolution With {.Outcome = MaterializeOutcome.UnsupportedCategory,
                                                  .LogFormID = npc.FormID, .LogEditorId = npc.EditorID,
                                                  .LogReason = "category has no complete materializer"}
        End Select
    End Function

    ''' <summary>La misma resolucion, con la fuente CLONADA, lista para viajar congelada en el override.
    ''' <para>⛔ Sin esto el snapshot guarda la instancia CACHEADA del parse -- la misma que el NPC Editor muta
    ''' en vivo para que el preview refleje la edicion. Un snapshot por referencia SEGUIRIA al terminal, y al
    ''' guardar se materializaria algo distinto de lo que el usuario aprobo en pantalla.</para>
    ''' <para>Los desenlaces sin fuente (`NotInheriting`, `NoSourceToLose`, `Unresolvable`) pasan tal cual: no
    ''' hay nada que clonar y siguen valiendo como respuesta.</para></summary>
    Friend Shared Function CongelarResolucion(resol As TraitsResolution) As TraitsResolution
        If resol.Source Is Nothing Then Return resol
        Dim congelada = resol
        congelada.Source = resol.Source.Copia()
        Return congelada
    End Function

    ''' <summary>What <see cref="MakeCategoryOwn"/> did. Not a success/failure flag — most are normal.</summary>
    Friend Enum MaterializeOutcome
        ''' <summary>The flag was already clear: the NPC's own data already wins. Nothing to do.</summary>
        NotInheriting = 0
        ''' <summary>Chain resolved to a single NPC_ template; fields copied in and the Use-X bit cleared.</summary>
        Materialized
        ''' <summary>Same, but the chain ran through a leveled list and one leaf was PINNED. The actor stops
        ''' re-rolling its template at spawn — intended: that is what "make this generic NPC editable" means.</summary>
        MaterializedFromLeveledPick
        ''' <summary>Flag set but there is no template source at all, so nothing could be inherited and
        ''' nothing was lost by clearing the bit.</summary>
        NoSourceToLose
        ''' <summary>Nothing to copy at all (unreadable source, cycle, or a list with no NPC_ leaves). The bit
        ''' was LEFT SET — the NPC keeps inheriting and its appearance is preserved.</summary>
        Unresolvable
        ''' <summary>The category has no complete materializer. The record and its flag are untouched.</summary>
        UnsupportedCategory
    End Enum

    Friend Structure TraitsResolution
        Public Outcome As MaterializeOutcome
        Public Source As NPC_Data
        Public LogFormID As UInteger
        Public LogEditorId As String
        Public LogReason As String
    End Structure

    ''' <summary>Walk the Traits template chain to the terminal NPC that actually provides the values (the
    ''' deepest source that itself does not inherit Traits), so the materialized values equal what the
    ''' engine's <c>CopyFromTemplate</c> chain would land on.
    '''
    ''' <para><b>LVLN — the case that used to be silently fatal.</b> The old walk called
    ''' <c>getParsedNpc(srcFid)</c> and treated its Nothing as "give up", then the caller cleared the flag
    ''' anyway. An LVLN template source always lands there (the resolver only returns NPC_ records), so the
    ''' single most common template shape in both games destroyed the NPC's appearance without a word.
    ''' MEASURED over the real load orders: FO4 1306 / 2126 Use-Traits NPCs reach an LVLN, SSE 1294 / 2461.</para>
    '''
    ''' <para><b>A leveled list gets PINNED, not refused.</b> The chain is followed through the LVLN by asking
    ''' <paramref name="resolveLvlnPick"/> for one leaf and continuing from it. Yes, that replaces a per-spawn
    ''' re-roll with a fixed actor — and that is the point: the user opened the editor to turn a generic NPC
    ''' into a concrete one, so pinning is the feature, not a side effect. MEASURED reach of this path:
    ''' FO4 1306 of 2126 Use-Traits NPCs (112 lists collapse to a single leaf anyway, 1194 are multi-leaf),
    ''' SSE 1294 of 2461 (6 single, 1288 multi).</para>
    '''
    ''' <para>Refusal is reserved for the case where there is nothing to pick FROM (unreadable record, cycle,
    ''' list with no NPC_ leaves) — measured 0 times in either vanilla load order.</para>
    ''' <para>⛔⛔ ES LA UNICA RESOLUCION DE CADENA DE LA APP (DECISIONES 14-sep, punto 11). Habia CINCO
    ''' caminantes con cinco respuestas distintas para la misma cadena: este, el del render
    ''' (`NpcStateResolver.ResolveTraitsStateFromNPC/ResolveInventoryStateFromNPC`, recursivo, con su propia
    ''' regla de lista), `NpcStateResolver.TerminalDe` (borrado en pre-S7 paso 6 §3r con la ley que lo usaba), el del panel de detalle
    ''' (`RecordDetailsTree.ResolverNpcHeredado`, que tomaba la PRIMERA entrada de una lista), el del filtro
    ''' (`NpcFilterIndex.ResolveSource`, que ante un ciclo devolvia el ultimo antes de repetir) y el de los
    ''' nombres heredados (`MainForm.ResolveInheritedFullName`, que cortaba en el primer eslabon CON nombre
    ''' aunque heredara Base Data). Hoy todos llaman aca; cada uno elige solo QUE HOJA de lista quiere
    ''' (<paramref name="resolveLvlnPick"/>) y que hace con la fuente.</para>
    ''' <para>⛔ Con las dos leyes que ningun caminante modelaba adentro:</para>
    ''' <list type="bullet">
    ''' <item>FO4 — bucket con el bit puesto y puntero 0, ilegible o LVLN sin hoja (en carga): el origen es
    ''' el del bucket ANTERIOR en el orden de la copia. Ver <see cref="OrigenDelBucketAnterior"/>.</item>
    ''' <item>SSE — colapso de la cadena en una LVLN (`0x1403C2620`..`0x1403C264B`, `0x1401DD260`): NO cambia
    ''' ninguna fuente de bucket, y por eso este caminante no lo aplica; ver
    ''' <see cref="BanderasDePlantillaEfectivas"/>, que tiene la demostracion y es la sede de las banderas y del
    ''' Unique efectivos.</item>
    ''' </list>
    ''' <para>⛔ Sin tope de profundidad: el conjunto de vistos corta el ciclo, que es la unica cadena que no
    ''' termina (el motor no tiene guarda: crashea; la app lo contesta `Unresolvable`).</para></summary>
    ''' <param name="firmaDe">FormID -> firma del record o Nothing si no existe (`NpcTemplateHelpers.FirmaDeRecord`).
    ''' ⛔ OBLIGATORIO: separa el puntero a LVLN (se resuelve por hoja) del puntero ILEGIBLE (FO4: origen del bucket
    ''' anterior). Sin firma esas dos clases son indistinguibles y la ley del punto 8 no se puede aplicar.</param>
    ''' <param name="resolveLvlnPick">⛔⛔ pre-S7 paso 6d (rv6-09): LA POLITICA DE HOJA, (ranura, lista) -> hoja. La ranura es el
    ''' bucket DUEÑO del puntero que pide la lista: <paramref name="category"/> para los eslabones de esta cadena, y el bucket
    ''' anterior para la lista de un bucket anterior (FO4, punto 8; RONDA 4 rev-10). Con «Calc For Each Template» (ACBS bit 9) cada
    ''' ranura tira aparte (0x140309E33..E44 / 0x140309F35..F44, P6-5), asi que la misma lista puede dar hojas distintas en dos ranuras:
    ''' la hoja es la de ESA ranura. Antes era `Func(lista) -> hoja` mas un adaptador que daba la misma hoja a toda ranura.</param>
    Friend Shared Function ResolverCadena(npc As NPC_Data,
                                          category As NPC_TemplateCategory,
                                          getParsedNpc As Func(Of UInteger, NPC_Data),
                                          resolveLvlnPick As Func(Of NPC_TemplateCategory, UInteger, UInteger),
                                          firmaDe As Func(Of UInteger, String),
                                          Optional plantillaDeLaRaiz As UInteger = 0UI) As TraitsResolution
        Dim res As New TraitsResolution
        If firmaDe Is Nothing Then Throw New ArgumentNullException(NameOf(firmaDe),
            "The chain resolution needs the record's signature: without it a pointer to an LVLN and an unreadable one are the same class.")
        If npc Is Nothing OrElse npc.Record Is Nothing Then
            res.Outcome = MaterializeOutcome.Unresolvable
            res.LogReason = "no NPC record"
            Return res
        End If
        res.LogFormID = npc.FormID
        res.LogEditorId = npc.EditorID
        Dim current = npc
        Dim seen As New HashSet(Of UInteger)
        Dim wentThroughLeveledList = False

        Do
            If Not NpcTemplateHelpers.HasTemplateFlag(current.Record.ConfigurationTemplateFlags, category) Then
                ' current owns the category → it is the source (unless it IS the original npc, which by
                ' contract inherits, so we only get here after ≥1 hop).
                If ReferenceEquals(current, npc) Then
                    res.Outcome = MaterializeOutcome.Unresolvable
                    res.LogReason = "the walk ended on the NPC itself"
                    Return res
                End If
                res.Outcome = If(wentThroughLeveledList, MaterializeOutcome.MaterializedFromLeveledPick, MaterializeOutcome.Materialized)
                res.Source = current
                If wentThroughLeveledList Then res.LogReason = $"0x{current.FormID:X8} '{current.EditorID}'"
                Return res
            End If

            ' pre-S7 paso 6c (P-LTPT): the legendary template replaces the ROOT's template in every category (0x140309DD8..DE0); the bit
            ' guard above still applies, because the copy looks at the root's bits (0x140309730, 0x140658282). 0 = the record's own.
            Dim srcFid = If(plantillaDeLaRaiz <> 0UI AndAlso ReferenceEquals(current, npc), plantillaDeLaRaiz,
                            NpcTemplateHelpers.ResolveTemplateSourceFormID(current, category))
            ' ⛔ `next_` Nothing al salir de este bloque = EL PUNTERO MURIO: bit sin TPLT/TPTA, record
            ' ilegible, lista sin hoja o hoja que no parsea. Las tres formas son UNA clase y se contestan
            ' juntas mas abajo -- se fueron arreglando de a una y cada vez volvia la que faltaba.
            Dim next_ As NPC_Data = Nothing
            Dim porQueMurio As String = Nothing
            ' ⛔⛔ DECISIONES 8-acotado (rev-01): la regla del bucket anterior es SOLO para "sin plantilla o plantilla
            ' que no existe": puntero 0, o un record que no existe / no es legible como plantilla (ni NPC_ ni LVLN).
            ' Un puntero a LVLN sigue el camino de la hoja; sin hoja cae a la regla de abajo (ultimo resuelto).
            Dim firma As String = Nothing
            If srcFid <> 0UI Then firma = firmaDe(srcFid)
            Dim punteroSinPlantilla As Boolean =
                srcFid = 0UI OrElse firma Is Nothing OrElse
                (Not String.Equals(firma, "NPC_", StringComparison.Ordinal) AndAlso
                 Not String.Equals(firma, "LVLN", StringComparison.Ordinal))
            If srcFid = 0UI Then
                porQueMurio = $"link 0x{current.FormID:X8} has the bit without TPLT/TPTA"
            Else
                If Not seen.Add(srcFid) Then
                    res.Outcome = MaterializeOutcome.Unresolvable
                    res.LogReason = $"cycle in the chain (0x{srcFid:X8} seen twice)"
                    Return res
                End If
                next_ = getParsedNpc(srcFid)
                If next_ Is Nothing Then
                    ' Not an NPC_ we can parse — a leveled list (the common case) or a missing/foreign record.
                    ' PIN one leaf and keep walking from it: the leaf may itself inherit Traits, in which case
                    ' the real source is further down the chain.
                    Dim pick As UInteger = 0UI
                    If resolveLvlnPick IsNot Nothing Then pick = resolveLvlnPick(category, srcFid)
                    If pick = 0UI Then
                        porQueMurio = $"link 0x{srcFid:X8} does not resolve (unreadable, or a list without a leaf)"
                    Else
                        If Not seen.Add(pick) Then
                            res.Outcome = MaterializeOutcome.Unresolvable
                            res.LogReason = $"cycle through leveled list 0x{srcFid:X8}"
                            Return res
                        End If
                        next_ = getParsedNpc(pick)
                        If next_ Is Nothing Then
                            porQueMurio = $"leaf 0x{pick:X8} cannot be parsed"
                        Else
                            wentThroughLeveledList = True
                        End If
                    End If
                End If
            End If

            ' ⛔⛔ PUNTO 8 — FALLOUT 4: UN PUNTERO MUERTO NO COPIA "DE NADIE". La copia de FO4 llama a la
            ' lambda `0x140664FC0` para los once buckets EN ORDEN (8,7,0,12,1,2,3,4,5,10,11: `0x14065812C`
            ' y siguientes) con UNA variable de origen compartida; la lambda solo la pisa con un puntero NPC_
            ' (`0x140664FE3`/`0x140665005` `cmp byte [..+0x1a],0x2d`), asi que un bucket cuyo puntero no es
            ' NPC_ copia del origen del bucket anterior. Ver `OrigenDelBucketAnterior`.
            ' ⛔ Skyrim no: sin puntero NO copia (`0x1403C1E5B je 0x1403C265A`), y ahi sigue valiendo lo de
            ' abajo -- los datos del eslabon son los suyos.
            ' ⛔ Y SOLO con `punteroSinPlantilla` (8-acotado): un puntero a LVLN sin hoja NO toma el bucket anterior.
            If next_ Is Nothing AndAlso punteroSinPlantilla AndAlso Not EsSse(current.Record) Then
                Dim previoDeLista As Boolean = False
                Dim previo = OrigenDelBucketAnterior(current, category, getParsedNpc, resolveLvlnPick, firmaDe, previoDeLista,
                                                     If(ReferenceEquals(current, npc), plantillaDeLaRaiz, 0UI))
                If previo IsNot Nothing Then
                    If Not seen.Add(previo.FormID) Then
                        res.Outcome = MaterializeOutcome.Unresolvable
                        res.LogReason = $"cycle in the chain (0x{previo.FormID:X8} seen twice, via the previous bucket)"
                        Return res
                    End If
                    next_ = previo
                    If previoDeLista Then wentThroughLeveledList = True
                End If
                ' ⛔ HUECO DECLARADO: si ningun bucket anterior aporto un NPC_, el motor copia del NPC POR
                ' DEFECTO que arma en memoria (`0x140665022`: `0x1431F11D8`, construido por `0x14064E700`).
                ' Ese NPC no es un record, la app no lo puede leer, y sus valores no estan transcritos: se
                ' cae a la regla de abajo (NO canonica para este caso).
            End If

            If next_ Is Nothing Then
                ' ⛔⛔ UN SALTO QUE FALLA NO BORRA LOS QUE SI RESOLVIERON. A profundidad >= 1 la fuente es
                ' el ULTIMO ESLABON RESUELTO: el motor camina la cadena PUNTERO POR PUNTERO hasta el ultimo
                ' (`TESNPC+0x270` en Fallout, `0x140658E80`-`0x...EAA`; `TESNPC+0x1F0` en Skyrim,
                ' `0x1403C2E20`-`0x...E49`) y se detiene donde el puntero muere; lo copiado hasta ahi ya esta.
                If Not ReferenceEquals(current, npc) Then
                    res.Outcome = If(wentThroughLeveledList,
                                     MaterializeOutcome.MaterializedFromLeveledPick,
                                     MaterializeOutcome.Materialized)
                    res.Source = current
                    res.LogReason = $"{porQueMurio}; the last one resolved is used, 0x{current.FormID:X8}"
                    Return res
                End If
                ' A profundidad 0 no se resolvio NADA: devolver el propio NPC como su fuente seria decir que
                ' se hereda de si mismo. Bit sin puntero = el motor no tiene nada que copiar.
                res.Outcome = If(srcFid = 0UI, MaterializeOutcome.NoSourceToLose, MaterializeOutcome.Unresolvable)
                res.LogReason = porQueMurio
                Return res
            End If

            current = next_
        Loop
    End Function

    ''' <summary>⛔ TODAS las fuentes posibles de <paramref name="category"/> para <paramref name="npc"/>: una por cada
    ''' combinacion de hojas de las listas niveladas que su cadena atraviesa, en el orden del archivo y sin repetir.
    ''' <para>NO es otro caminante: corre <see cref="ResolverCadena"/> (la sede, con sus leyes: bucket anterior de FO4,
    ''' ultimo eslabon resuelto, ciclos) con una politica de hoja que contesta una ASIGNACION lista -> hoja. La primera
    ''' lista que la cadena pregunta sin estar asignada abre una rama por cada hoja suya. La asignacion es por LISTA
    ''' porque el motor comparte la eleccion de hoja de una LVLN entre buckets (`0x140309E4E`). Termina porque cada rama
    ''' fija una lista mas y las de una cadena son finitas. Una rama sin fuente (`Source Is Nothing`) no aporta.</para>
    ''' <para>Sin fuentes si el NPC no tiene el bit o ninguna rama da fuente. <c>RamasSinFuente</c> cuenta las ramas
    ''' terminales sin fuente: es diagnostico (el censo del probe lo publica), no cambia las fuentes.</para>
    ''' <para>MEDIDO (1-oct-2026, Base Data, orden de carga completo, `TemplateMaterializeProbe --censo-nombres-lista`):
    ''' SSE 3512 herederos, 731 con mas de una fuente (hasta 31); FO4 1913, 1072 (hasta 30). Ninguna cadena pregunta
    ''' mas de una lista; ninguna rama sin fuente.</para></summary>
    ''' <param name="hojasDe">Lista -> sus hojas NPC_ en el orden del archivo (the law at the names row's level, `LeveledListLaw.HojasPosiblesPorLista`, rv-92).</param>
    ''' <param name="vaciaEnElArchivo">La lista no nombra a nadie en su record, a ningun nivel: lo que la rama daria lo pone quien la llene en la partida, asi que
    ''' la rama no da fuente y se cuenta en <c>RamasDeListaVacia</c>. Nothing = no se distingue.</param>
    Friend Shared Function FuentesPosibles(npc As NPC_Data,
                                           category As NPC_TemplateCategory,
                                           getParsedNpc As Func(Of UInteger, NPC_Data),
                                           hojasDe As Func(Of UInteger, List(Of UInteger)),
                                           firmaDe As Func(Of UInteger, String),
                                           Optional vaciaEnElArchivo As Func(Of UInteger, Boolean) = Nothing) As ResultadoDeFuentes
        Dim fuentes As New List(Of NPC_Data)
        Dim ramasSinFuente = 0, corridas = 0, ramasDeListaVacia = 0
        If npc Is Nothing OrElse npc.Record Is Nothing OrElse hojasDe Is Nothing Then Return New ResultadoDeFuentes(fuentes, 0, 0)
        If Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, category) Then Return New ResultadoDeFuentes(fuentes, 0, 0)
        Dim vistas As New HashSet(Of UInteger)
        Dim pendientes As New Stack(Of Dictionary(Of UInteger, UInteger))
        pendientes.Push(New Dictionary(Of UInteger, UInteger))
        While pendientes.Count > 0
            Dim asig = pendientes.Pop()
            Dim libre As UInteger = 0UI, pideUnaVacia = False
            Dim hojaAsignada = Function(lista As UInteger) As UInteger
                                   Dim h As UInteger = 0UI
                                   If asig.TryGetValue(lista, h) Then Return h
                                   Dim hs = hojasDe(lista)
                                   If hs Is Nothing OrElse hs.Count = 0 Then
                                       If vaciaEnElArchivo IsNot Nothing AndAlso vaciaEnElArchivo(lista) Then pideUnaVacia = True
                                       Return 0UI
                                   End If
                                   If libre = 0UI Then libre = lista
                                   Return hs(0)
                               End Function
            Dim r = ResolverCadena(npc, category, getParsedNpc, Function(b As NPC_TemplateCategory, l As UInteger) hojaAsignada(l), firmaDe)
            corridas += 1
            If libre <> 0UI Then
                ' Al reves: la pila saca la ultima primero, y las fuentes salen en el orden del archivo.
                Dim hs = hojasDe(libre)
                For k = hs.Count - 1 To 0 Step -1
                    Dim nueva As New Dictionary(Of UInteger, UInteger)(asig)
                    nueva(libre) = hs(k)
                    pendientes.Push(nueva)
                Next
                Continue While
            End If
            If pideUnaVacia Then
                ramasDeListaVacia += 1
                Continue While
            End If
            If r.Source Is Nothing OrElse r.Source.Record Is Nothing Then
                ramasSinFuente += 1
                Continue While
            End If
            If vistas.Add(r.Source.FormID) Then fuentes.Add(r.Source)
        End While
        Return New ResultadoDeFuentes(fuentes, ramasSinFuente, corridas, ramasDeListaVacia)
    End Function

    ''' <summary>El FULL que una fuente de Base Data le deja al heredero: el suyo, o vacio si no lo trae
    ''' (`MaterializeBaseData`: si la fuente no trae FULL, el heredero tampoco). Una sede para el nombre heredado, los nombres
    ''' posibles y el censo del probe (aud-B-05). Los oraculos de los gates la escriben aparte a proposito.</summary>
    Friend Shared Function FullQueDejaLaFuente(fuente As NPC_Data) As String
        Return If(fuente.Record.NamePresente, If(fuente.Record.Name, ""), "")
    End Function

    ''' <summary>Lo que devuelve <see cref="FuentesPosibles"/>: las fuentes (orden del archivo, sin repetir) y cuantas
    ''' ramas terminaron sin fuente; <c>Corridas</c> = cuantas veces corrio la sede (diagnostico del censo, aud-A-01).</summary>
    Friend NotInheritable Class ResultadoDeFuentes
        Public ReadOnly Property Fuentes As IReadOnlyList(Of NPC_Data)
        Public ReadOnly Property RamasSinFuente As Integer
        Public ReadOnly Property Corridas As Integer
        Public ReadOnly Property RamasDeListaVacia As Integer
        Public Sub New(fuentes As List(Of NPC_Data), ramasSinFuente As Integer, corridas As Integer, Optional ramasDeListaVacia As Integer = 0)
            Me.RamasDeListaVacia = ramasDeListaVacia
            Me.Fuentes = fuentes
            Me.RamasSinFuente = ramasSinFuente
            Me.Corridas = corridas
        End Sub
    End Class

    ''' <summary>El orden en que la copia de Fallout 4 (`0x1406580A0`) llama a la lambda `0x140664FC0`, con el
    ''' bucket en edx: `0x140658140` (8), `0x1406581CE` (7), `0x14065826B` (0), `0x140658535` (0xC),
    ''' `0x14065857C` (1), `0x1406586AE` (2), `0x140658700` (3), `0x140658768` (4), `0x1406587DE` (5),
    ''' `0x140658825` (0xA), `0x140658872` (0xB). Los buckets 6 y 9 no pasan por la lambda.</summary>
    Private Shared ReadOnly OrdenDeCopiaFo4 As NPC_TemplateCategory() = {
        NPC_TemplateCategory.Inventory, NPC_TemplateCategory.BaseData, NPC_TemplateCategory.Traits,
        NPC_TemplateCategory.Keywords, NPC_TemplateCategory.Stats, NPC_TemplateCategory.Factions,
        NPC_TemplateCategory.SpellList, NPC_TemplateCategory.AIData, NPC_TemplateCategory.AIPackages,
        NPC_TemplateCategory.DefaultPackageList, NPC_TemplateCategory.AttackData}

    ''' <summary>⛔⛔ PUNTO 8 (FO4): el origen que la copia deja en su variable compartida ANTES de llegar al
    ''' bucket <paramref name="category"/> de <paramref name="eslabon"/>.
    ''' <para>La lambda `0x140664FC0`, por bucket, en orden: (1) `0x140664FD9 call 0x140309770` trae el puntero
    ''' del bucket y, si es NPC_ (`0x140664FE3`), lo deja como origen; (2) si viene el arreglo de hojas del
    ''' spawn por lista y la ranura del bucket es NPC_ (`0x140665005`), lo pisa; (3) si el origen sigue vacio,
    ''' pone el NPC por defecto (`0x140665022`). La variable NO se reinicia entre buckets
    ''' (`0x14065812C mov [rbp+0x30],r15` una sola vez; cada vuelta la reescribe con el retorno), y la lambda se
    ''' llama para los once buckets tenga o no el bit: el bit se mira DESPUES (`0x140658155 call 0x140309730`).</para>
    ''' <para>El puntero del bucket es la sede de la app (`NpcTemplateHelpers.ResolveTemplateSourceFormID`:
    ''' TPTA[k], si no TPLT). La hoja del paso (2) es la que elige <paramref name="resolveLvlnPick"/> para esa
    ''' lista, que la app comparte entre buckets igual que el motor (`0x140309E4E`).</para>
    ''' <para>Devuelve Nothing si ningun bucket anterior aporto un NPC_ (el motor pondria el NPC por defecto, que
    ''' la app no modela) o si <paramref name="category"/> no pasa por la lambda (6, 9).</para></summary>
    Private Shared Function OrigenDelBucketAnterior(eslabon As NPC_Data,
                                                    category As NPC_TemplateCategory,
                                                    getParsedNpc As Func(Of UInteger, NPC_Data),
                                                    resolveLvlnPick As Func(Of NPC_TemplateCategory, UInteger, UInteger),
                                                    firmaDe As Func(Of UInteger, String),
                                                    ByRef deLista As Boolean,
                                                    Optional plantillaDelEslabon As UInteger = 0UI) As NPC_Data
        deLista = False
        Dim hasta = Array.IndexOf(OrdenDeCopiaFo4, category)
        If hasta < 0 Then Return Nothing
        Dim origen As NPC_Data = Nothing
        ' ⛔ R9: se recorre HASTA el bucket pedido y el ultimo que aporta GANA -- la lambda reescribe la MISMA variable
        ' en cada vuelta (`0x140664FED mov [rdx],rax`), no se queda con el primero.
        For i = 0 To hasta - 1
            ' ⛔ Sin el bit de ESE bucket no hay puntero: `0x140309770` devuelve 0 (`0x140309783`) y la lambda
            ' no toca el origen. `ResolveTemplateSourceFormID` no mira el bit, asi que la guarda va aca.
            If Not NpcTemplateHelpers.HasTemplateFlag(eslabon.Record.ConfigurationTemplateFlags,
                                                      OrdenDeCopiaFo4(i)) Then Continue For
            ' pre-S7 paso 6c (P-LTPT): the root's pointer of every bucket is the legendary template when it is chosen (0x140309DD8..DE0)
            Dim ptr = If(plantillaDelEslabon <> 0UI, plantillaDelEslabon, NpcTemplateHelpers.ResolveTemplateSourceFormID(eslabon, OrdenDeCopiaFo4(i)))
            If ptr = 0UI Then Continue For
            Dim n = getParsedNpc(ptr)
            Dim viaLista = False
            ' ⛔ R1 (8-acotado): un puntero a LVLN aporta origen SOLO por la hoja (la ranura del spawn,
            ' `0x140665005`); sin hoja no aporta. Un puntero que no es LVLN no pide hoja.
            If n Is Nothing AndAlso resolveLvlnPick IsNot Nothing AndAlso
               String.Equals(firmaDe(ptr), "LVLN", StringComparison.Ordinal) Then
                ' ⛔ rev-10: con el bucket DUEÑO del puntero, no con el que se esta resolviendo.
                Dim hoja = resolveLvlnPick(OrdenDeCopiaFo4(i), ptr)
                If hoja <> 0UI Then
                    n = getParsedNpc(hoja)
                    viaLista = n IsNot Nothing
                End If
            End If
            If n IsNot Nothing Then
                origen = n
                deLista = viaLista
            End If
        Next
        Return origen
    End Function

    ''' <summary>Las banderas de plantilla y el bit Unique que el motor deja en memoria.</summary>
    Friend Structure BanderasEfectivas
        ''' <summary>Template Flags efectivas (u16).</summary>
        Public TemplateFlags As UShort
        ''' <summary>ACBS Flags con el Unique (0x20) efectivo.</summary>
        Public AcbsFlags As UInteger
        ''' <summary>True si la cadena llego a un eslabon no-NPC_ y el motor la colapso.</summary>
        Public Colapso As Boolean
    End Structure

    ''' <summary>⛔⛔ PUNTO 7 — SKYRIM: EL COLAPSO DE LA CADENA EN UNA LISTA NIVELADA. Sede de las banderas y del
    ''' Unique EFECTIVOS; la consumen el panel de detalle y todo el que muestre esas banderas.
    ''' <para>Al final de la copia (`0x1403C2620`..`0x1403C264B`) el motor llama a `0x1401DD260` desde el propio
    ''' NPC: arranca con 0xFFFF, y mientras el eslabon sea NPC_ (`0x1401DD270 cmp byte [rcx+0x1a],0x2b`) le hace
    ''' AND con sus Template Flags (`0x1401DD27A and word [r8],dx` sobre `[rcx+0x4a]`) y salta al TPLT
    ''' (`0x1401DD27E mov rcx,[rcx+0x60]`). Si llega a un puntero nulo devuelve 0 y no pasa nada; si llega a un
    ''' no-NPC_ (la lista) lo devuelve, y el motor fija TPLT := ese eslabon (`0x1401DCB30`) y Template Flags :=
    ''' el AND (`0x1401DCB50`). Al ENTRAR a la copia, con la misma pregunta, apaga el Unique 0x20
    ''' (`0x1403C1FC8`..`0x1403C1FF5`: `shr eax,5 / test al,1` -> `0x1401DD260` -> `0x1401DD2C0(this,0x20,0,1)`).</para>
    ''' <para>FO4 no tiene colapso (el unico AND sobre las banderas, `0x14030A0CA`, es del bit 15): devuelve las
    ''' crudas.</para>
    ''' <para>⛔⛔ POR QUE `ResolverCadena` NO LO APLICA, Y NO ES UNA OMISION. El colapso corre DESPUES de la
    ''' copia del mismo NPC, y cada eslabon inicializa su plantilla ANTES de copiar (SSE `0x1403C1F97`..`0x1403C1FBC`),
    ''' asi que lo que un NPC trae de un NPC_ de su cadena ya quedo copiado con sus bits CRUDOS. Las banderas
    ''' colapsadas solo gobiernan la copia del SPAWN desde la hoja, y un bucket k llega a la lista caminando por
    ''' bits crudos si y solo si todos los NPC_ hasta la lista tienen k, que es exactamente "k esta en el AND".
    ''' Para un bucket fuera del AND el caminante ya se detuvo en el primer eslabon sin el bit, que es de donde
    ''' vinieron los datos. ⇒ la fuente de cada bucket es la MISMA con o sin colapso; lo que cambia es el valor
    ''' de las banderas y del Unique en memoria. Por eso esta sede no es un parametro del caminante: aplicarle
    ''' el AND a la raiz daria "no hereda" para datos que el motor SI copio al cargar.</para>
    ''' <para>Ciclo de NPC_: el motor no termina; la app no inventa un estado y devuelve las crudas.</para></summary>
    ''' <param name="firmaDe">FormID -> firma del record ("NPC_", "LVLN", ...) o Nothing si no existe. Hace
    ''' falta porque un puntero ILEGIBLE en memoria es nulo (no colapsa) y una lista no.</param>
    Friend Shared Function BanderasDePlantillaEfectivas(npc As NPC_Data,
                                                        getParsedNpc As Func(Of UInteger, NPC_Data),
                                                        firmaDe As Func(Of UInteger, String)) As BanderasEfectivas
        Dim crudas As New BanderasEfectivas
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return crudas
        crudas.TemplateFlags = npc.Record.ConfigurationTemplateFlags
        crudas.AcbsFlags = npc.Record.ConfigurationFlags
        If Not EsSse(npc.Record) OrElse getParsedNpc Is Nothing OrElse firmaDe Is Nothing Then Return crudas
        Dim acumulado As UShort = &HFFFFUS
        Dim actual = npc
        Dim vistos As New HashSet(Of UInteger)
        Do
            If Not vistos.Add(actual.FormID) Then Return crudas
            acumulado = acumulado And actual.Record.ConfigurationTemplateFlags
            Dim tplt = actual.Record.Plantilla()
            If tplt = 0UI Then Return crudas
            Dim firma = firmaDe(tplt)
            If firma Is Nothing Then Return crudas
            If Not String.Equals(firma, "NPC_", StringComparison.Ordinal) Then
                Dim colapsada = crudas
                colapsada.TemplateFlags = acumulado
                colapsada.AcbsFlags = crudas.AcbsFlags And Not AcbsBitUnique
                colapsada.Colapso = True
                Return colapsada
            End If
            Dim siguiente = getParsedNpc(tplt)
            If siguiente Is Nothing OrElse siguiente.Record Is Nothing Then Return crudas
            actual = siguiente
        Loop
    End Function

    ''' <summary>ACBS Unique. El bit que `0x1403C1FEE lea edx,[r8+0x20]` apaga.</summary>
    Private Const AcbsBitUnique As UInteger = &H20UI

    ''' <summary>⛔⛔ EL SEXO EFECTIVO: el bit ACBS 0x1 que el motor deja en la base viva de este NPC (puntos 3, 4
    ''' y 15, DECISIONES 14-sep).
    ''' <para>El bit 0 FUSIONA el 0x1 desde la plantilla (`TraitsAcbsFlagsMask` = 0x80001: SSE 0x1403C20E3,
    ''' FO4 0x1406582C5), asi que para un heredero el bit PROPIO es letra muerta. `ActorBase.GetSex` lee el ACBS&amp;1
    ''' de la base viva (SSE 0x140A3E060 -> 0x1403AFEB0, FO4 0x14114A680 -> 0x1406448B0), que ya trae la fusion.</para>
    ''' <para>⛔ La ley de QUE se fusiona no se repite aca: es la misma mascara que usa `MaterializeTraits`, y la
    ''' FUENTE sale de la sede unica de cadena (<see cref="ResolverCadena"/>).</para>
    ''' <para>Sin fuente (`Unresolvable`, `NoSourceToLose`) el motor no copia nada y vale el propio.</para>
    ''' <para>⚠ PARCIAL por construccion en una cadena que pasa por una lista de SEXOS MEZCLADOS: el sexo lo decide
    ''' la hoja de CADA spawn; aca vale el de la hoja que eligio la politica con la que se resolvio <paramref name="fuente"/>.</para>
    ''' <para>⛔⛔ RONDA 19 (rev-59): recibe la FUENTE YA RESUELTA en vez de resolverla adentro. El guardado pregunta por el
    ''' sexo Y por la raza del mismo heredero, y las dos son proyecciones de la MISMA fuente de Traits
    ''' (<c>NpcOverrideSaver.FuenteDeTraitsParaGuardado</c>): resolver la cadena aca otra vez era una segunda politica de
    ''' hoja escrita en otro lugar. La ley de QUE se proyecta (la mascara) sigue viviendo aca.</para>
    ''' <para>⛔⛔ RONDA 20a (rev-63): no lee el bit de Traits. «Sin el bit ⇒ el propio» vive SOLO en la fuente
    ''' (<c>NpcOverrideSaver.FuenteDeTraitsParaGuardado</c> devuelve la resolucion vacia); aca solo `Source Is Nothing`.</para></summary>
    Friend Shared Function SexoEfectivo(npc As NPC_Data, fuente As TraitsResolution) As Boolean
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return False
        Dim propio = (npc.Record.ConfigurationFlags And 1UI) <> 0UI
        Dim r = fuente
        If r.Source Is Nothing OrElse r.Source.Record Is Nothing Then Return propio
        Return (r.Source.Record.ConfigurationFlags And NpcTemplateHelpers.TraitsAcbsFlagsMask And 1UI) <> 0UI
    End Function

    ''' <summary>Returns the terminal effective owner used to seed an editor panel. If the chain cannot be
    ''' resolved, returns the original NPC so the UI never fabricates data or diverges from MakeCategoryOwn.</summary>
    Friend Shared Function ResolveEffectiveSourceForEditor(npc As NPC_Data,
                                                            category As NPC_TemplateCategory,
                                                            getParsedNpc As Func(Of UInteger, NPC_Data),
                                                            resolveLvlnPick As Func(Of NPC_TemplateCategory, UInteger, UInteger),
                                                            firmaDe As Func(Of UInteger, String)) As NPC_Data
        If npc Is Nothing OrElse Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, category) Then Return npc
        Dim resolution = ResolverCadena(npc, category, getParsedNpc, resolveLvlnPick, firmaDe)
        If resolution.Outcome = MaterializeOutcome.Materialized OrElse
           resolution.Outcome = MaterializeOutcome.MaterializedFromLeveledPick Then Return resolution.Source
        Return npc
    End Function

    ''' <summary>Copy the Traits appearance/identity set from the resolved source into <paramref name="npc"/>.
    ''' Unconditional per-field overwrite (verdict c): the source is exactly what the engine would have
    ''' copied, so the NPC ends up identical to its in-template look. The caller re-applies the user's edit
    ''' AFTER this, so the edited field is not lost.
    ''' <para>Un campo que la fuente NO declara se SACA del destino: copiar el valor y dejar el subrecord
    ''' puesto lo convertiria en un valor propio que la plantilla nunca tuvo.</para></summary>
    Private Shared Sub MaterializeTraits(npc As NPC_Data, src As NPC_Data)
        Dim d = npc.Record, s = src.Record
        ' Scalar identity FormIDs the overlay never owns — always materialize.
        CopiarReferencia(d, s.RacePresente, s.Race, "RNAM", Sub(v) d.Race = v)
        CopiarReferencia(d, s.VoicePresente, s.Voice, "VTCK", Sub(v) d.Voice = v)
        CopiarReferencia(d, s.DeathItemPresente, s.DeathItem, "INAM", Sub(v) d.DeathItem = v)
        CopiarReferencia(d, s.FarAwayModelPresente, s.FarAwayModel, "ANAM", Sub(v) d.FarAwayModel = v)
        ' Su DISTANCIA es un campo del DNAM, y viaja por ESTE bucket — no por Stats, donde estaba.
        CopiarDistanciaDeModeloLejano(d, s)

        ' ⛔ Cuatro canales que el motor copia bajo el bit 0 y la app no copiaba. Los tres primeros
        ' son BLOQUES — el motor los mueve enteros— asi que va `CopiarSubrecord`, que copia el NODO y
        ' se lleva tambien lo que ninguna propiedad modela; enumerar campos perderia justo eso.
        '   OBND  0x1403C225D sub_140276CC0, 12 bytes (TESForm+0x20). FO4 0x14065846E sub_1404579C0.
        '   NAM9  SSE sub_1403BDFC0 :0x1403BE165, bloque de 0x5C en +0x258 (0x4C de floats)
        '   NAMA  el MISMO bloque, +0x4C (0x10 de uints)
        CopiarSonidos(d, s)
        d.CopiarSubrecord(s, "OBND")
        d.CopiarSubrecord(s, "NAM9")
        d.CopiarSubrecord(s, "NAMA")
        ' ⛔⛔ NAM8 (nivel de sonido) y el grupo Destructible: los copia el bit 0 en los DOS juegos y la
        ' app no los copiaba. Salieron del CENSO de todo par origen->destino del bloque del bit 0, no de
        ' una lista de memoria -- eran el par 9 de 9 en los dos, o sea el ultimo renglon de la tabla.
        '   NAM8  SSE 0x1403C224A movzx eax,[rsi+0x245] / 0x1403C2251 mov [rdi+0x215],al
        '         FO4 0x140658443 / 0x14065844A  (+0x2E9 -> +0x281)
        '   DEST  SSE 0x1403C2194 call sub_1401D2AF0 (componente en TESNPC+0xF0)
        '         FO4 0x1406583D4 call sub_1402FD6C0 (TESNPC+0x138)
        ' ⛔ `NAM8` es `.AsRequired()` en los dos esquemas, asi que "el origen no lo trae" es esquina de
        ' plugin malformado; `CopiarSubrecord` BORRA el del destino en ese caso, que es lo mas cerca del
        ' motor que se puede estar sin inventarle un valor.
        d.CopiarSubrecord(s, "NAM8")
        d.CopiarGrupo(s, "Destructible")
        ' ⛔⛔ STCP (Animation Sound -> STAG), SOLO FO4 y bajo el bit 0. El loader del `NPC_` lo
        ' consume -- 0x1406503FC `cmp ecx,0x50435453` ('STCP') / 0x140650402 `je 0x14065048C` /
        ' 0x140650492 `call sub_140313280`-- y el bloque del bit 0 copia su componente:
        '     0x140658451  mov rax,[rcx] / 0x140658454 call [rax+0x230]   getter en el ORIGEN
        '     0x14065845D  lea rcx,[r14-8] / 0x140658464 call [rsi+0x28]  copia al DESTINO
        ' (`BGSSoundTagComponent` por RTTI; su copia es 0x140257920, que guarda en una tabla global bajo
        ' el lock 0x1430E73F8 -- la misma forma que el FMIN.)
        ' ⛔ YO HABIA REFUTADO ESTE CANAL diciendo que `STCP` no existe en el `NPC_`. Era FALSO: barri el
        ' bloque del esquema empezando en el `ACBS` (`WbSchemaGen_FO4.vb:1828`) y `STCP` esta en la :1827,
        ' UNA LINEA ANTES del inicio de mi ventana. La refutacion salio de un instrumento mal apuntado, no
        ' de una medicion. SSE no declara `STCP` en el bloque del `NPC_`.
        If TryCast(s, Canon.NpcFO4) IsNot Nothing AndAlso TryCast(d, Canon.NpcFO4) IsNot Nothing Then
            d.CopiarSubrecord(s, "STCP")
        End If
        ' NAM7 (peso). Solo Skyrim: en FO4 el peso viaja por MWGT, que ya se copia mas abajo.
        ' ⛔⛔ EL `Else` NO ES DEFENSIVO: el motor copia este campo INCONDICIONALMENTE. Medido en
        ' `SkyrimSE.exe`, cuatro copias seguidas sin un solo test ni salto:
        '     0x1403C2146: mov eax,[rsi+0x1F8] / 0x1403C214C: mov [rdi+0x1C8],eax   <- NAM6
        '     0x1403C2152: mov eax,[rsi+0x1FC] / 0x1403C2158: mov [rdi+0x1CC],eax   <- NAM7
        '     0x1403C215E: mov rax,[rsi+0x108] / 0x1403C2165: mov [rdi+0xD8],rax    <- WNAM
        '     0x1403C216C: mov rax,[rsi+0x210] / 0x1403C2173: mov [rdi+0x1E0],rax   <- ANAM
        ' Lo mismo en FO4 para MWGT (0x140658359..0x140658379). ⇒ si el terminal NO trae peso, el
        ' heredero tampoco puede quedarse con el suyo: el motor le copia el patron de bits del
        ' terminal, sea cual sea. Sin este `Else` el heredero conservaba SU peso mientras en pantalla
        ' se veia el del terminal — el residuo real de la DECISION 17b, y el unico de sus cuatro
        ' canales que segula abierto: NAM9 y NAMA ya se copian con `CopiarSubrecord` (que BORRA el del
        ' destino cuando el origen no lo trae) y TINI esta fuera de alcance porque el bit 0 de SSE no
        ' lo copia.
        Dim sPeso = TryCast(s, Canon.NpcSSE), dPeso = TryCast(d, Canon.NpcSSE)
        If sPeso IsNot Nothing AndAlso dPeso IsNot Nothing Then
            If sPeso.WeightPresente Then
                dPeso.Weight = sPeso.Weight   ' 0x1403C2152 -> +0x1FC
            Else
                d.QuitarSubrecord("NAM7")
            End If
        End If
        d.ConfigurationFlags = MergeMaskedFlags(d.ConfigurationFlags, s.ConfigurationFlags,
                                                NpcTemplateHelpers.TraitsAcbsFlagsMask)
        ' ⛔ ACA SE COPIABA LA DISPOSICION BASE, y el motor NO la copia en ninguno de los dos: llama al
        ' setter con el valor DEL PROPIO DESTINO. SSE `0x1403C2188 movzx edx, word [rdi+0x18]` (rdi =
        ' destino+0x30) -> `0x1403C218F sub_1401DD490` = `mov [rcx+0x18],dx` con rcx=rdi: lee y escribe
        ' LA MISMA direccion. FO4 `0x140658387 movzx edx, word [r14+0x14]` (r14 = destino+0x68) ->
        ' `sub_14030A8D0`. El origen (rsi / [rbp+0x30]) no participa: es auto-escritura mas notificacion.
        ' ⚠️ Y esto NO alcanza para que la app deje de copiarla: el editor la vuelve a traer del
        ' TERMINAL (`NpcEditor_Form` :399 la muestra, :616 la congela, :1331 la escribe). Ese arreglo va
        ' aparte y esta declarado.
        ' ⛔ CNAM se fue a `MaterializeStats`: el motor lo copia bajo el bit 1 (Use Stats), no bajo el
        ' 0. Medido por los limites de bucket — la copia (SSE 0x1403C233E, FO4 0x1406585B7) cae entre el
        ' gate del bucket 1 (SSE 0x1403C232A / FO4 0x140658596) y el del 2.
        ' ⛔ ZNAM se fue a `MaterializeAIData`: su bucket es el 4, no el 0. La copia (SSE
        ' 0x1403C2502/0x1403C250E por el par virtual +0x2A0/+0x2A8, FO4 0x1406587B1/0x1406587BD por
        ' +0x340/+0x348) cae entre el gate del bucket 4 y el del 5.

        ' Height — not overlay-owned.
        If s.TieneAltura() Then d.PonerAltura(s.Altura()) Else d.QuitarSubrecord("NAM6")
        If s.TieneAlturaMaxima() Then d.PonerAlturaMaxima(s.AlturaMaxima()) Else d.QuitarSubrecord("NAM4")

        ' ⛔ Aca habia un `If Not skipOverlayOwned` que salteaba estos campos cuando el NPC tenia
        ' overlay. Se fue con el REORDEN: ahora se materializa PRIMERO y el overlay se estampa
        ' DESPUES, asi que gana por llegar ultimo y campo por campo. El salteo era un booleano
        ' GRUESO por NPC — un overlay de solo CUERPO hacia saltear TODA la cara.
        CopiarReferencia(d, s.SkinPresente, s.Skin, "WNAM", Sub(v) d.Skin = v)
        ' HCLF/BCLF. Antes viajaba el valor y no la presencia, asi que un NPC materializado cuyo record
        ' propio no traia HCLF se quedaba con el color de la plantilla en memoria y SIN el subrecord en el
        ' plugin. MEDIDO (TemplateTraitsProbe, load orders reales): SSE 2 NPC, FO4 0.
        CopiarReferencia(d, s.HairColorPresente, s.HairColor, "HCLF", Sub(v) d.HairColor = v)
        If s.TieneColorDeBarba() Then d.PonerColorDeBarba(s.ColorDeBarba()) Else d.QuitarSubrecord("BCLF")
        ' FTST (face TextureSet) — Traits bucket per TraitsState, resolved through the chain by the RENDER
        ' (NpcStateResolver.ResolveTraitsStateFromNPC → state.HeadTextureFormID). It was never materialized,
        ' so clearing Use-Traits dropped the inherited face TXST and the head fell back to the race DFTM in
        ' ApplyRaceFallbacks. MEASURED: SSE 40 NPCs lose a real FTST (e.g. TreasCorpseVampire* ←
        ' EncVampire01*F = 02006F9C); FO4 0 (its templated NPCs duplicate the value on their own record).
        CopiarReferencia(d, s.HeadTexturePresente, s.HeadTexture, "FTST", Sub(v) d.HeadTexture = v)
        ' QNAM (texture lighting / body skin tone). Lo lee el render como color y el plugin lo guarda como
        ' cuatro floats: es UN campo, no dos, asi que copiarlo entero es copiar el subrecord.
        ' MEDIDO: SSE 40 NPC, FO4 0.
        If s.TextureLightingRedPresente Then
            d.TextureLightingRed = s.TextureLightingRed
            d.TextureLightingGreen = s.TextureLightingGreen
            d.TextureLightingBlue = s.TextureLightingBlue
            Dim sf4 = TryCast(s, Canon.NpcFO4)
            Dim df4 = TryCast(d, Canon.NpcFO4)
            If sf4 IsNot Nothing AndAlso df4 IsNot Nothing AndAlso sf4.TextureLightingAlphaPresente Then
                df4.TextureLightingAlpha = sf4.TextureLightingAlpha
            End If
        Else
            d.QuitarSubrecord("QNAM")
        End If
        ' MWGT TAL CUAL (pre-S7 paso 11, revisor ronda 11-2 rev11-04, decision del usuario del 14-dic): los tres floats crudos de la fuente,
        ' el centinela incluido, o sin el subregistro si la fuente no lo trae. Antes, un 7F7FFFFF x3 («Default»: el motor sortea,
        ' 0x14065A525..53A) se leia como «sin valor» y el destino quedaba SIN MWGT (el motor: el 1/3 del constructor, 0x14064ED33..5B).
        d.CopiarPesoCrudo(s)
        d.PonerPartesDeCabeza(s.PartesDeCabeza())
        d.PonerMorfosDeCara(s.MorfosDeCara())
        CopiarCapasDeTinte(d, s)
        CopiarMorfosDeRegion(d, s)
        ' ⛔ MRSV NO se copia. Medido: vive en `TESNPC+0x2D8` (load 0x14065ECA7) y **ninguna
        ' escritura de la funcion de copia toca ese offset**, en ningun bucket. La negativa se
        ' apoya en un censo POR CAMPO que cubre las tres formas de despacho mas los callees, con
        ' 0 de 64 sin delimitar — no en un barrido de instrucciones, que es lo que ya mintio tres
        ' veces en esta ola. El heredero se queda con las suyas, que es lo que hace el motor.
        ' ⚠️ FMIN se resolvio DESPUES, y por otro camino — ver el comentario de mas abajo. Lo que
        ' el censo por campo dio primero fue SIN_RESOLVER, porque su valor no va a ningun
        ' `TESNPC+K`; recien al abrir el setter aparecio la tabla lateral.
        ' ⛔ FMIN tampoco se copia, y costo fundarlo porque NO vive en el `TESNPC`.
        ' Su handler (0x1406503D4) lee el float y llama a `sub_140654DC0(this, xmm1)`, que NO
        ' escribe ningun `TESNPC+K`: mete el par (NPC, valor) en una TABLA LATERAL GLOBAL
        ' —`0x142F092B8` para insertar (`sub_1406637B0`), `0x142F092B0` para sacar
        ' (`sub_140667430`)— y el default 1.0 significa *no esta en la tabla*. Es la misma forma
        ' que el `BGSSoundTagComponent` de FO4.
        ' ⇒ la pregunta correcta no era "que escritura toca su offset" sino "alguien de la copia
        ' toca ESA TABLA". Medido sobre la funcion entera y sus **47 callees directos** (las 16
        ' hojas sin `.pdata` recorridas hasta su `ret`): **0 accesos**. No lo copia ningun bucket.

        ' Object Template (OBTS) — las combinaciones de mods de los robots. NO la posee el overlay (nunca las
        ' toca). El editor de Object Template las reescribe DESPUES de que MakeCategoryOwn vuelve.
        d.ReemplazarCombinations(s.CombinacionesDelNpc())
        ' APPR (Attach Parent Slots) — viaja por la cadena de Traits: el motor COPIA el BGSAttachParentArray
        ' entero de la hoja de la ranura 0 (Fallout4.exe 0x140658482..49A: NPC+0x220 <- hoja+0x220 con
        ' CopyComponent 0x14024E9E0, que pisa el arreglo), junto con el OBJT (0x14065849D..4B8) y la raza
        ' (0x1406582F1..2FC). Alimenta la semilla de ObjectTemplateResolver.SemillaNpc, que le suma la APPA de
        ' la raza de la hoja (0x140657D80). MEDIDO (re\paso3\semilla\medir_semilla.txt): en 209 pares
        ' (NPC, hoja) la semilla del NPC propio (su APPR y su raza) no es la de la hoja (p. ej. DLC01LvlMechBot
        ' dlcrobot.esm:001A83 trae eyebot_eyebotzapper; sus hojas, ap_bot_botcore/botlegs por la raza).
        d.PonerRanurasDeEnganche(s.RanurasDeEnganche())
    End Sub

    ''' <summary>Copia un campo de referencia entero: si la fuente lo declara se escribe, y si no se SACA del
    ''' destino. Escribir el valor sin mirar la presencia le inventaria al destino un subrecord que la fuente
    ''' no tiene.</summary>
    Private Shared Sub CopiarReferencia(destino As Canon.INpc, presente As Boolean, valor As UInteger,
                                        firma As String, escribir As Action(Of UInteger))
        If presente Then
            escribir(valor)
        Else
            destino.QuitarSubrecord(firma)
        End If
    End Sub

    ''' <summary>Copia las capas de tinte de cara de un record al otro, reemplazando las que el destino
    ''' tenia. El destino queda con las mismas capas, en el mismo orden y con los mismos campos
    ''' declarados: lo que la fuente no trae, el destino tampoco.
    ''' <para>Solo Fallout 4: Skyrim no declara TETI/TEND y la copia no hace nada.</para></summary>
    ''' <summary>Las capas de tinte de la cara (FO4). Se copia el GRUPO entero, no campo por campo.
    ''' <para>⛔ Aca se enumeraban los siete campos con guarda de presencia, y el `TEND` quedaba
    ''' distinto del origen — el gate lo reportaba como "no copiado". La causa no era la que se
    ''' supuso: el `TEND` declara `Value`, un struct `Color` con Red/Green/Blue **mas un byte
    ''' `Unused`**, y un `Template Color Index`. Ese byte no tiene propiedad generada, asi que
    ''' enumerar campos lo perdia siempre. Es literalmente lo que advierte el docstring de
    ''' `CopiarSubrecord`: *copiar el NODO se lleva tambien lo que ninguna propiedad muestra —los
    ''' tramos de relleno sin usar— y el record re-emite byte a byte; enumerar los campos a mano
    ''' pierde justo los que no se modelan*.</para>
    ''' <para>Y encaja con el motor, que mueve el contenedor entero: `sub_1403FE7C0` = Clear del
    ''' destino (`0x1404030E0`) + copiar, llamado en `0x1406516D9`-`0x140651752`. Si la plantilla no
    ''' trae, `0x140651768`/`0x140651796` lo destruyen — y `CopiarGrupo` hace lo mismo: si el origen
    ''' no lo trae, saca el del destino.</para></summary>
    Private Shared Sub CopiarCapasDeTinte(destino As Canon.INpc, origen As Canon.INpc)
        If TryCast(destino, Canon.NpcFO4) Is Nothing OrElse TryCast(origen, Canon.NpcFO4) Is Nothing Then Return
        destino.CopiarGrupo(origen, "Face Tinting Layers")
    End Sub

    ''' <summary>Copia los morfos por region de cara de un record al otro. Mismo criterio que
    ''' <see cref="CopiarCapasDeTinte"/>.</summary>
    Private Shared Sub CopiarMorfosDeRegion(destino As Canon.INpc, origen As Canon.INpc)
        Dim d = TryCast(destino, Canon.NpcFO4)
        Dim s = TryCast(origen, Canon.NpcFO4)
        If d Is Nothing OrElse s Is Nothing Then Return
        While d.FaceMorphs.Count > 0
            If Not d.QuitarFaceMorphs(0) Then Exit While
        End While
        For Each m In s.FaceMorphs
            Dim e = d.AgregarFaceMorphs()
            If e Is Nothing Then Return
            If m.FaceMorphIndexPresente Then e.FaceMorphIndex = m.FaceMorphIndex
            If m.ValuesPositionXPresente Then e.ValuesPositionX = m.ValuesPositionX
            If m.ValuesPositionYPresente Then e.ValuesPositionY = m.ValuesPositionY
            If m.ValuesPositionZPresente Then e.ValuesPositionZ = m.ValuesPositionZ
            If m.ValuesRotationXPresente Then e.ValuesRotationX = m.ValuesRotationX
            If m.ValuesRotationYPresente Then e.ValuesRotationY = m.ValuesRotationY
            If m.ValuesRotationZPresente Then e.ValuesRotationZ = m.ValuesRotationZ
            If m.ValuesScalePresente Then e.ValuesScale = m.ValuesScale
            If m.ValuesUnknownPresente Then e.ValuesUnknown = CType(m.ValuesUnknown?.Clone(), Byte())
        Next
    End Sub

    ''' <summary>Los campos del <c>AIDT</c> que el motor copia, POR JUEGO.
    ''' <para>⛔⛔ ACA HABIA UNA LEY FALSA, y su premisa era que en memoria el <c>AIDT</c> tiene el
    ''' layout del archivo (8 u8 + 3 u32) y que el motor copia un PREFIJO —SSE hasta <c>Warn</c>, FO4 hasta
    ''' <c>Warn/Attack</c>—. Los dos loaders REEMPAQUETAN, y esta medido:</para>
    ''' <code>
    ''' setter FO4 sub_14030C5A0
    '''   0x14030C6D1  lea  rsi,[rdi+0xc]        ; destino de los radios
    '''   0x14030C6D7  mov  ebp,3                ; son TRES
    '''   0x14030C6F0  mov  eax,[r14]            ; bucle: u32 del archivo
    '''   0x14030C6F3  mov  ecx,0xffff
    '''   0x14030C6F8  cmp  eax,ecx
    '''   0x14030C6FA  cmovb cx,ax               ; SATURA
    '''   0x14030C6FE  mov  [rsi],cx             ; y guarda U16
    '''   0x14030C6DC  cmp  byte [r14+0x14],cl   ; No Slow Approach
    '''   0x14030C6E8  mov  [rdi+0x14],ecx       ;   = bit 0 de +0x14
    ''' copia SSE sub_1401DE8F0 : add rcx,8 / add rdx,8 / movsd + mov eax,[rdx+8]  ==> +0x08..+0x13
    ''' copia FO4 sub_14030C2E0 : add rcx,8 / add rdx,8 / movups                   ==> +0x08..+0x17
    ''' </code>
    ''' <para>Con ese layout —bitfield en +0x08..+0x0B, los tres radios como u16 en +0x0C/+0x0E/+0x10—
    ''' las dos copias significan otra cosa: <b>los DOS juegos copian los TRES radios</b>, y FO4 ademas
    ''' <c>No Slow Approach</c>. A la app le faltaban <c>Attack</c> en los dos y <c>Warn/Attack</c> en SSE.</para>
    ''' <para>⛔ Y el byte +0x07 (<c>Unused</c> en Skyrim, <c>Unknown</c> en Fallout 4) SALE de las listas:
    ''' el setter no lo guarda en ningun lado, asi que copiarlo era copiar de MAS -- bytes al ESP que el
    ''' motor nunca habria movido.</para>
    ''' <para>Los 3 bytes de relleno del final de FO4 tambien se llaman <c>Unknown</c>; al no nombrar ese
    ''' campo, ninguno de los dos entra.</para></summary>
    Private Shared ReadOnly CamposAidtSse As String() = {
        "Aggression", "Confidence", "Energy Level", "Morality", "Mood", "Assistance",
        "Aggro Radius Behavior", "Warn", "Warn/Attack", "Attack"}
    Private Shared ReadOnly CamposAidtFo4 As String() = {
        "Aggression", "Confidence", "Energy Level", "Morality", "Mood", "Assistance",
        "Aggro Radius Behavior", "Warn", "Warn/Attack", "Attack", "No Slow Approach"}

    ''' <summary>El bucket 4 (Use AI Data). Tres canales medidos: <c>AIDT</c> (parcial), <c>ZNAM</c> y
    ''' <c>GNAM</c>.
    ''' <para>⛔ Antes esta categoria no estaba soportada, y eso tenia una consecuencia peor que una
    ''' copia mal puesta: como <c>ZNAM</c> se editaba bajo Traits, <b>ninguna secuencia de la UI podia
    ''' bajar el bit 4</b>, asi que el motor le pisaba el Combat Style al cargar y la edicion del
    ''' usuario desaparecia en el juego, sin error y sin log.</para>
    ''' <para>Citas: <c>AIDT</c> SSE <c>0x1403C24F4</c> / FO4 <c>0x1406587A1</c>; <c>ZNAM</c> SSE
    ''' <c>0x1403C2502</c>+<c>0x1403C250E</c> / FO4 <c>0x1406587B1</c>+<c>0x1406587BD</c>; <c>GNAM</c>
    ''' SSE <c>0x1403C251B</c> (+0x1D0) / FO4 <c>0x1406587CE</c> (+0x250).</para></summary>
    ''' <summary>⛔ El canal de SONIDOS del actor, con su bit derivado. Era el ultimo hueco declarado
    ''' del bucket 0 y el unico rojo que quedaba en los dos juegos.
    ''' <para>El motor tiene tres casos (SSE <c>0x1403C21A7</c>-<c>0x1403C2243</c>, FO4
    ''' <c>0x1406583D9</c>-<c>0x140658436</c>): si la plantilla es DUEÑA de su contenedor, el heredero
    ''' recibe uno PROPIO y se le copia el de la plantilla; si la plantilla NO es dueña porque hereda
    ''' de mas arriba, el heredero libera el suyo y queda con el puntero COMPARTIDO.</para>
    ''' <para>A nivel de record eso es exactamente: o copio el grupo y declaro que son propios, o tomo
    ''' su <c>CSCR</c> —de quien los hereda— y dejo de declarar grupo. El bit <c>0x100</c> sale de cual
    ''' de las dos paso, nunca del origen: es estado DERIVADO.</para>
    ''' <para>⚠️ El caso 2 (la plantilla es dueña pero su contenedor esta vacio) es la unica asimetria
    ''' que queda entre los dos motores — SSE deja intacto el del heredero y FO4 lo destruye— y NO se
    ''' replica: no es observable en el record, porque un grupo vacio y un grupo ausente se emiten
    ''' igual. Queda dicho para que no se lo busque de nuevo.</para></summary>
    Private Shared Sub CopiarSonidos(d As Canon.INpc, s As Canon.INpc)
        Dim grupo = If(EsSse(d), "Sound Types", "Actor Sounds")
        If d.CopiarGrupo(s, grupo) Then
            ' La plantilla es dueña: el heredero pasa a serlo tambien, y deja de heredarlos de nadie.
            d.QuitarSubrecord("CSCR")
            d.ConfigurationFlags = d.ConfigurationFlags Or NpcTemplateHelpers.AcbsBitSonidosPropios
        Else
            ' La plantilla los hereda: el heredero hereda de la MISMA fuente y no declara propios.
            d.CopiarSubrecord(s, "CSCR")
            d.ConfigurationFlags = d.ConfigurationFlags And Not NpcTemplateHelpers.AcbsBitSonidosPropios
        End If
    End Sub

    ''' <summary>⚠⚠ SIN LLAMADOR EN PRODUCCION, y va dicho aca para que nadie lo tome por vivo.
    ''' <para>Censado: `NpcEditor_Form` tiene <b>cero</b> referencias a listas de paquetes y a la raza
    ''' de ataque, y `NpcRecordOverride` no tiene campo para ninguna de las dos. O sea que **ninguna
    ''' edicion del usuario puede pedir estas dos categorias**: los unicos que las ejercitan son
    ''' `BucketTraitsGate` y `ProbeCategoryOwn`.</para>
    ''' <para>No es codigo muerto para borrar — es la ley del motor transcrita con cita y medida por el
    ''' gate, lista para cuando el editor exponga esos campos. Pero mientras no los exponga, **el gate
    ''' mide un sujeto que el producto no corre**, y eso hay que saberlo al leer su verde.</para></summary>
    ''' <summary>El bucket 10 (Use Def Pack List): el paquete por defecto mas las listas de override.
    ''' <para>SSE: <c>DPLT</c> en <c>0x1403C2556</c>/<c>0x1403C255D</c> (+0x228) y las CUATRO listas
    ''' por <c>0x1403C2572</c> → <c>sub_1401DAB00</c>, que hace cuatro stores CONSECUTIVOS
    ''' (+0x168/+0x170/+0x178/+0x180) <b>sin ninguna rama por lista</b>: no pueden diferir entre si.
    ''' FO4: <c>DPLT</c> en <c>0x14065885D</c> (+0x2C0) y SEIS por <c>0x140658864</c> →
    ''' <c>sub_140306E40</c> (+0x1C8..+0x1F0) — las mismas cuatro mas <c>FCPL</c> y <c>RCLR</c>, que
    ''' no existen en Skyrim.</para></summary>
    ''' <summary>⛔ Mismo caso que <see cref="MaterializeAttackData"/>: sin llamador de producción porque el
    ''' editor no expone el bucket 10, pero con su ley medida y ejercitada por el gate. No es código muerto.</summary>
    Private Shared Sub MaterializeDefPackList(npc As NPC_Data, src As NPC_Data)
        Dim d = npc.Record, s = src.Record
        CopiarReferencia(d, s.DefaultPackageListPresente, s.DefaultPackageList, "DPLT",
                         Sub(v) d.DefaultPackageList = v)
        CopiarReferencia(d, s.SpectatorOverridePackageListPresente, s.SpectatorOverridePackageList, "SPOR",
                         Sub(v) d.SpectatorOverridePackageList = v)
        CopiarReferencia(d, s.ObserveDeadBodyOverridePackageListPresente, s.ObserveDeadBodyOverridePackageList, "OCOR",
                         Sub(v) d.ObserveDeadBodyOverridePackageList = v)
        CopiarReferencia(d, s.GuardWarnOverridePackageListPresente, s.GuardWarnOverridePackageList, "GWOR",
                         Sub(v) d.GuardWarnOverridePackageList = v)
        CopiarReferencia(d, s.CombatOverridePackageListPresente, s.CombatOverridePackageList, "ECOR",
                         Sub(v) d.CombatOverridePackageList = v)
        ' Las dos que solo tiene Fallout 4.
        Dim sf4 = TryCast(s, Canon.NpcFO4), df4 = TryCast(d, Canon.NpcFO4)
        If sf4 IsNot Nothing AndAlso df4 IsNot Nothing Then
            CopiarReferencia(df4, sf4.FollowerCommandPackageListPresente, sf4.FollowerCommandPackageList, "FCPL",
                             Sub(v) df4.FollowerCommandPackageList = v)
            CopiarReferencia(df4, sf4.FollowerElevatorPackageListPresente, sf4.FollowerElevatorPackageList, "RCLR",
                             Sub(v) df4.FollowerElevatorPackageList = v)
        End If
    End Sub

    ''' <summary>El bucket 11 (Use Attack Data): la raza de ataque y el array de ataques.
    ''' <para>En memoria el motor deja un <b>puntero COMPARTIDO</b> al mapa del terminal
    ''' (<c>0x1403C25AD</c> → <c>sub_1401D1AC0</c>, con <c>lock inc</c> del refcount; FO4
    ''' <c>0x1406588BA</c> → <c>sub_1402FC670</c>), y tiene una asimetria medida: si el origen usa el
    ''' default de SU raza, SSE <b>conserva</b> el mapa propio del heredero (<c>0x1403C259D je</c>) y
    ''' FO4 igual lo asigna.</para>
    ''' <para>⛔ Nada de eso es expresable en un ESP — no hay "puntero compartido" en un record— asi
    ''' que lo canonico es lo unico OBSERVABLE: el heredero termina con los ataques y la raza de
    ''' ataque del terminal. La asimetria queda dicha para que no se la busque de nuevo.</para>
    ''' <para>Y el respaldo de SSE <c>0x1403C25B2</c>/FO4 <c>0x1406588C9</c> (si quedo sin mapa, se le pone el
    ''' de SU PROPIA raza) tampoco entra: es reconstruccion en runtime desde la raza, que el motor
    ''' rehace en cada carga.</para></summary>
    ''' <summary>⛔ SIN llamador de PRODUCCIÓN, y NO es código muerto — el comentario está para que el
    ''' próximo que pase no lo borre. El editor no expone campos de los buckets 10 (Default Package List) ni
    ''' 11 (Attack Data): eso es una FEATURE que no existe, no una ley que falte. La ley sí existe, está
    ''' medida contra el binario, y está EJERCITADA: `BucketTraitsGate` materializa estos dos buckets en sus
    ''' corridas 10 y 11, y `G14` les mide además el viaje al ESP escrito.
    ''' <para>El día que el editor exponga esos campos, lo único que hace falta es el latch en el override —
    ''' la materialización ya está acá y ya está probada.</para></summary>
    Private Shared Sub MaterializeAttackData(npc As NPC_Data, src As NPC_Data)
        Dim d = npc.Record, s = src.Record
        CopiarReferencia(d, s.AttackRacePresente, s.AttackRace, "ATKR", Sub(v) d.AttackRace = v)
        d.CopiarGrupo(s, "Attacks")
        ' ⛔ `ATKT` viaja con el grupo, y eso NO es copia de mas. El motor no hace NADA con `ATKT` en el
        ' camino de `NPC_`: llega al despacho (`0x1406508C2`), el handler cae al `jne 0x1406FF867` de
        ' `0x1406FF69C` = ret, y se descarta **sin consumir payload**. Su otra aparicion, `0x140688F63`,
        ' es el `LoadForm` de RACE, no el de `NPC_`.
        ' ⇒ Sobre un campo que el motor NUNCA CARGA no existe la ley "no lo copies": el bucket 11 mueve un
        ' PUNTERO al mapa de attack data, y el mapa no tiene ranura para `ATKT`. Las dos formas de escribir
        ' el ESP — con el campo y sin el — cargan al MISMO estado de runtime, y eso esta MEDIDO, no
        ' argumentado. `BucketTraitsGate` lo declara en `DESCARTADOS_POR_BUCKET`, lo IMPRIME con su cita, y
        ' tiene un control (C2b) que se pone rojo si la exclusion deja de usarse — una excusa que no tapa
        ' nada es candidata a estar tapando otra cosa.
        ' ⛔ Y se copia el GRUPO, no campo por campo: copiar por nodo perderia los tramos que ninguna
        ' propiedad modela, que es el mismo defecto que hubo que arreglar en `TEND`.
        ' ⚠ Queda una pregunta abierta, que no cambia nada de lo anterior: por que el esquema declara
        ' `ATKT` en `NPC_` si el loader lo tira — campo que solo vive en RACE, o hueco del motor.
    End Sub

    Private Shared Sub MaterializeAIData(npc As NPC_Data, src As NPC_Data)
        Dim d = npc.Record, s = src.Record
        ' ⛔ El retorno NO se descarta: si el destino no trae `AIDT`, `FindField` falla para todos los
        ' nombres, se copia CERO y el bit 4 se bajaria igual — heredero sin AI Data y sin que nadie se
        ' entere. Si el origen lo trae y no se copio nada, es cableado roto.
        Dim copiados = d.CopiarCamposDeSubrecord(s, "AIDT", If(EsSse(d), CamposAidtSse, CamposAidtFo4))
        If copiados = 0 AndAlso Canon.WbEdit.FindSubrecord(TryCast(s, Canon.CanonView)?.Node, "AIDT") IsNot Nothing Then
            Throw New InvalidOperationException(
                "MaterializeAIData: the source has AIDT and no field was copied (were the schema's names changed?)")
        End If
        CopiarReferencia(d, s.CombatStylePresente, s.CombatStyle, "ZNAM", Sub(v) d.CombatStyle = v)
        CopiarReferencia(d, s.GiftFilterPresente, s.GiftFilter, "GNAM", Sub(v) d.GiftFilter = v)
    End Sub

    Private Shared Sub MaterializeBaseData(npc As NPC_Data, src As NPC_Data)
        Dim d = npc.Record, s = src.Record
        ' ⛔ RONDA 5: el bit 7 copia FULL y SHRT. SSE, bloque del bit 7 (gate `0x1403C204B mov edx,7` ->
        ' `0x1403C2053 call 0x1401DCAF0`): `0x1403C2071 call 0x1401E82D0` (TESFullName, origen +0xD8 -> destino +0xA8) y
        ' `0x1403C2084 call 0x140EB11E0` (nombre corto, origen +0x208 -> destino +0x1D8), antes de la mascara de
        ' `0x1403C208F` y del `0x1403C209B call 0x1401DD2A0`. FO4, bloque del bit 7 (gate `0x1406581E0 mov edx,7` ->
        ' `0x1406581E8 call 0x140309730`): `0x14065820B call 0x140315EC0` (TESFullName, origen +0x120 -> destino +0xB8) y
        ' `0x140658222 call 0x14167CD70` (nombre corto, origen +0x298 -> destino +0x230).
        If s.NamePresente Then d.Name = s.Name Else d.QuitarSubrecord("FULL")
        If s.ShortNamePresente Then d.ShortName = s.ShortName Else d.QuitarSubrecord("SHRT")
        ' La mascara de Base Data es un dato POR JUEGO, y el juego sale del RECORD, no de un global:
        ' asi el materializador sigue siendo probable sin levantar `Config_App`.
        d.ConfigurationFlags = MergeMaskedFlags(d.ConfigurationFlags, s.ConfigurationFlags,
                                                NpcTemplateHelpers.BaseDataAcbsFlagsMask(EsSse(d)))
        ' ⛔ NTRM (terminal nativa), SOLO FO4 y bajo ESTE bucket: 0x140658260 `call sub_140256B40` sobre
        ' `TESNPC+0x208` (BGSNativeTerminalForm), dentro del bloque del bit 7. Faltaba.
        Dim sf As Canon.NpcFO4 = TryCast(s, Canon.NpcFO4), df As Canon.NpcFO4 = TryCast(d, Canon.NpcFO4)
        If sf IsNot Nothing AndAlso df IsNot Nothing Then
            CopiarReferencia(d, sf.NativeTerminalPresente, sf.NativeTerminal, "NTRM",
                             Sub(v) df.NativeTerminal = v)
        End If
    End Sub

    Private Shared Sub MaterializeStats(npc As NPC_Data, src As NPC_Data)
        Dim d = npc.Record, s = src.Record
        ' DNAM: en Fallout 4 son las estadisticas calculadas y en Skyrim el bloque de habilidades. Se copia
        ' el subrecord entero, que es lo que el motor copia por esta categoria.
        ' ⛔ De todo el `DNAM`, este bucket posee SOLO las habilidades — y en FO4, NADA.
        CopiarHabilidadesDelDnam(d, s)
        ' CNAM (Class). Su bucket es ESTE, no Traits: SSE 0x1403C2337/0x1403C233E (+0x1C0), FO4
        ' 0x1406585AC/0x1406585B7 (+0x240), los dos dentro del bloque del bit 1.
        CopiarReferencia(d, s.ClassPresente, s.[Class], "CNAM", Sub(v) d.[Class] = v)
        ' Los dos bits que se copian tal cual, y despues la REGLA del 0x10, que no es una mascara.
        d.ConfigurationFlags = MergeMaskedFlags(d.ConfigurationFlags, s.ConfigurationFlags,
                                                NpcTemplateHelpers.StatsAcbsFlagsMaskPlana)
        d.ConfigurationFlags = NpcTemplateHelpers.AplicarReglaAutoCalc(d.ConfigurationFlags, s.ConfigurationFlags)
        d.PonerNivelDeConfiguracion(s.NivelDeConfiguracion())
        d.ConfigurationCalcMinLevel = s.ConfigurationCalcMinLevel
        d.ConfigurationCalcMaxLevel = s.ConfigurationCalcMaxLevel
        ' ⛔ Bleedout Override: lo copia el bit 1 en los DOS juegos y faltaba en los dos.
        '   SSE 0x1403C244C movzx eax,word [rsi+0x4e] / 0x1403C2450 mov [rdi+0x1e],ax
        '   FO4 0x140658695 movzx ecx,word [rax+0x80] / 0x1406586A0 mov [r14+0x18],cx
        ' Es un campo del ACBS, no un subrecord propio, asi que va por la propiedad y no por CopiarSubrecord.
        ' ⛔⛔ SE COPIA EL VALOR Y NO SE TOCA LA PRESENCIA. `PonerPresencia(ruta, False)` es
        ' `WbEdit.QuitarCampo`, y sobre `ACBS\Configuration\Bleedout Override` eso SACA UN MIEMBRO de un
        ' struct de TAMANO FIJO: con un `ACBS` de version vieja -- que tiene otro layout-- el destino
        ' quedaria con un ACBS recortado. Ningun otro campo del ACBS que copia esta funcion toca
        ' `Presente`, y el motor tampoco: copia el u16 que el loader dejo en memoria, sea cual sea.
        d.ConfigurationBleedoutOverride = s.ConfigurationBleedoutOverride

        Dim sf4 = TryCast(s, Canon.NpcFO4), df4 = TryCast(d, Canon.NpcFO4)
        If sf4 IsNot Nothing AndAlso df4 IsNot Nothing Then
            df4.ConfigurationXPValueOffset = sf4.ConfigurationXPValueOffset
            ' ⛔ PRPS bajo el bit 1, SOLO FO4: 0x140658644 `call sub_140256EF0` sobre `TESNPC+0x1A0`
            ' (BGSPropertySheet por RTTI). Faltaba, y ademas el editor lo escribe sin materializar
            ' -- ver `NpcEditor_Form`.
            d.CopiarSubrecord(s, "PRPS")
        End If
        Dim ss = TryCast(s, Canon.NpcSSE), ds = TryCast(d, Canon.NpcSSE)
        If ss IsNot Nothing AndAlso ds IsNot Nothing Then
            ds.ConfigurationMagickaOffset = ss.ConfigurationMagickaOffset
            ds.ConfigurationStaminaOffset = ss.ConfigurationStaminaOffset
            ds.ConfigurationSpeedMultiplier = ss.ConfigurationSpeedMultiplier
            ds.ConfigurationHealthOffset = ss.ConfigurationHealthOffset
        End If
    End Sub

    ''' <summary>⛔⛔ EL `DNAM` NO TIENE UN DUEÑO: TIENE CUATRO. Aca habia un `CopiarDnam` que lo
    ''' copiaba entero desde `MaterializeStats`, con el comentario *«es lo que el motor copia por esta
    ''' categoria»*. Medido en los dos binarios, eso es falso — y en FO4 lo es para el subrecord
    ''' ENTERO: ni un solo campo del `DNAM` viaja bajo Use Stats.</summary>
    ''' <remarks>
    ''' <code>
    ''' tramo                                    SSE           FO4          bucket
    ''' 18 Skill Values + 18 Skill Offsets       +0x190..1B3   (no existe)  1 Stats
    ''' Health/Magicka/Stamina | Calc.Health/AP  +0x1B4/6/8    +0x238/23A   NINGUNO — se DERIVAN
    ''' Far Away Model Distance                  +0x1BA        +0x23C       0 Traits
    ''' Geared Up Weapons                        +0x241        +0x23E       8 Inventory
    ''' </code>
    ''' <para>⛔ Y `QuitarSubrecord("DNAM")` desde Stats se llevaba puestos los tramos de Traits y de
    ''' Inventory del DESTINO, que ese bucket no gobierna. Por eso ninguna de las tres partes lo
    ''' hace: sacar el subrecord entero es una operacion que no le pertenece a ningun bucket.</para>
    ''' </remarks>
    ' ⛔ Friend y no Private: el NPC Editor y el applier escriben el DNAM POR PORCION con estas MISMAS
    ' tres funciones. Reescribirlas alla serian dos leyes de "que tramo es de quien".
    Friend Shared Sub CopiarHabilidadesDelDnam(destino As Canon.INpc, origen As Canon.INpc)
        ' Solo SSE: FO4 no tiene habilidades en el DNAM (sus skills viajan como actor values del
        ' PropertySheet). Citas de la copia: SSE 0x1403C23CA (16 B) / 0x1403C23D8 / 0x1403C23E6 (16 B) /
        ' 0x1403C23F4, todas dentro del bloque del bit 1.
        Dim ss = TryCast(origen, Canon.NpcSSE), ds = TryCast(destino, Canon.NpcSSE)
        If ss Is Nothing OrElse ds Is Nothing Then Return
        While ds.SkillValues.Count > 0
            If Not ds.QuitarSkillValues(0) Then Exit While
        End While
        For Each v In ss.SkillValues
            Dim e = ds.AgregarSkillValues()
            If e IsNot Nothing Then e.Skill = v.Skill
        Next
        While ds.SkillOffsets.Count > 0
            If Not ds.QuitarSkillOffsets(0) Then Exit While
        End While
        For Each v In ss.SkillOffsets
            Dim e = ds.AgregarSkillOffsets()
            If e IsNot Nothing Then e.Skill = v.Skill
        Next
    End Sub

    ''' <summary>La distancia del modelo lejano viaja en TRAITS, no en Stats. SSE `0x1403C217A`
    ''' (+0x1BA), FO4 `0x1406583A1` (+0x23C).
    ''' <para>⚠️ No es el mismo tipo en los dos: en SSE el archivo trae un `Single` y el parser lo
    ''' convierte a u16 con saturacion (`sub_1403BB6E0`, `minss` 65535 + `cvttss2si`); en FO4 ya es
    ''' u16. Por eso hay una rama por juego y no un camino unico.</para></summary>
    Friend Shared Sub CopiarDistanciaDeModeloLejano(destino As Canon.INpc, origen As Canon.INpc)
        Dim sf4 = TryCast(origen, Canon.NpcFO4), df4 = TryCast(destino, Canon.NpcFO4)
        If sf4 IsNot Nothing AndAlso df4 IsNot Nothing Then
            If sf4.FarAwayModelDistancePresente Then df4.FarAwayModelDistance = sf4.FarAwayModelDistance
            Return
        End If
        Dim ss = TryCast(origen, Canon.NpcSSE), ds = TryCast(destino, Canon.NpcSSE)
        If ss Is Nothing OrElse ds Is Nothing Then Return
        If ss.PlayerSkillsFarAwayModelDistancePresente Then
            ds.PlayerSkillsFarAwayModelDistance = ss.PlayerSkillsFarAwayModelDistance
        End If
    End Sub

    ''' <summary>El byte de *geared up weapons* viaja en INVENTORY. SSE `0x1403C2045` (+0x241),
    ''' FO4 `0x1406581BE` (+0x23E). Es un campo del `DNAM` que no viaja con el resto del `DNAM`:
    ''' el mismo error de forma que tenia `CNAM`.</summary>
    Friend Shared Sub CopiarArmasListas(destino As Canon.INpc, origen As Canon.INpc)
        Dim sf4 = TryCast(origen, Canon.NpcFO4), df4 = TryCast(destino, Canon.NpcFO4)
        If sf4 IsNot Nothing AndAlso df4 IsNot Nothing Then
            If sf4.GearedUpWeaponsPresente Then df4.GearedUpWeapons = sf4.GearedUpWeapons
            Return
        End If
        Dim ss = TryCast(origen, Canon.NpcSSE), ds = TryCast(destino, Canon.NpcSSE)
        If ss Is Nothing OrElse ds Is Nothing Then Return
        If ss.PlayerSkillsGearedUpWeaponsPresente Then
            ds.PlayerSkillsGearedUpWeapons = ss.PlayerSkillsGearedUpWeapons
        End If
    End Sub

    Private Shared Function MergeMaskedFlags(current As UInteger, source As UInteger, mask As UInteger) As UInteger
        Return (current And Not mask) Or (source And mask)
    End Function

    ''' <summary>El juego, deducido del RECORD y no de un global: `NpcSSE` y `NpcFO4` son las dos
    ''' clases concretas, y el materializador ya baja a ellas con `TryCast` en otros cuatro sitios.</summary>
    Friend Shared Function EsSse(r As Canon.INpc) As Boolean
        Return TypeOf r Is Canon.NpcSSE
    End Function

    ''' <summary>Baja el bit de <paramref name="category"/> en las banderas de plantilla, para que el emisor
    ''' escriba el valor bajado y el motor saltee la copia de esa categoria.</summary>
    Private Shared Sub ClearFlagBit(npc As NPC_Data, category As NPC_TemplateCategory)
        Dim mask As UShort = CUShort(1 << CInt(category))
        npc.Record.ConfigurationTemplateFlags = CUShort(npc.Record.ConfigurationTemplateFlags And Not mask)
    End Sub

End Class
