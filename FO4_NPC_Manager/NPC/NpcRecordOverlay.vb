Imports FO4_Base_Library
Imports FO4_Base_Library.Canon.CanonInterpretacion

''' <summary>
''' Reusable NPC record-parsing and LooksMenu preset overlay helpers. App-specific
''' (NPC_Manager only — Wardrobe_Manager has no NPC concept), so they live in this app's
''' NPC/ folder, not in FO4_Base_Library.
'''
''' Single-source-of-truth for the orchestration "fetch NPC record → parse → apply overlay".
''' Both the render path (NpcRenderContext.GetParsedNpc / MainForm.ApplyPresetOverlayToNpcData) and
''' the offline bake (FaceGenBuilder) consume this module so the two views never drift.
''' </summary>
Public Module NpcRecordOverlay

    ''' <summary>Parse the NPC record at the given FormID into NPC_Data. Returns Nothing if
    ''' the record is missing or has the wrong signature. The pluginManager is the single
    ''' source of records — no static state.</summary>
    Public Function GetParsedNpc(formID As UInteger, pluginManager As PluginManager) As NPC_Data
        Dim rec = pluginManager.GetRecord(formID)
        If rec Is Nothing OrElse rec.Header.Signature <> "NPC_" Then Return Nothing
        Dim pluginName = If(rec.SourcePluginName <> "", rec.SourcePluginName, "Unknown")
        Return RecordParsers.ParseNPC(rec, pluginManager)
    End Function

    ''' <summary>Hook opcional: fid → raza EFECTIVA (el <c>NpcRecordOverride.RaceFormID</c> del editor), 0 = sin
    ''' override. Lo setea MainForm al iniciar (mirror de <c>NpcMorphResolver.SliderCatalog</c>); la CLI y los
    ''' probes nunca lo setean → no-op. Consumido por <see cref="ResolveOverlaidNpcData"/> para que el BAKE vea la
    ''' misma raza que el render (state.RaceFormID) — sin esto, un cambio de raza en el editor bakeaba FaceTint/
    ''' FaceGen con el catálogo de la raza VIEJA (npcData crudo) mientras el render usaba la nueva (render==bake).</summary>
    Public Property EffectiveRaceResolver As Func(Of UInteger, UInteger)

    ''' <summary>Convenience composition of <see cref="GetParsedNpc"/> + <see cref="ApplyPresetOverlayToNpcData"/>:
    ''' fetch+parse the NPC record and apply the LooksMenu preset overlay in one call. Returns Nothing if the
    ''' NPC record doesn't resolve. Single source of truth for the FaceGen bake paths (FaceGenBuilder.BuildCharGen /
    ''' .BakeFaceTextures, FaceGenBuildPipeline.BuildBakeState) which all needed the same two-step sequence.</summary>
    ''' <param name="lectura">⛔⛔ RONDA 20b (D2): de donde salen el record del NPC y los de su cadena, y con que hoja. Antes
    ''' `raw` y el lector de la cadena re-parseaban del PLUGIN, asi que el horneado no veia las ediciones de la sesion -- ni
    ''' la del propio NPC ni la de sus plantillas -- mientras el render si. OBLIGATORIO: la politica la decide el llamador
    ''' (la app, una lectura congelada de la sesion; Bake All y la CLI, el parse de su orden de carga).</param>
    Public Function ResolveOverlaidNpcData(npcFormID As UInteger,
                                           pluginManager As PluginManager,
                                           lectura As LecturaDeCadena,
                                           appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset),
                                           Optional lmSkinTemplateResolver As ResolveLmSkinTemplateDelegate = Nothing,
                                           Optional ByRef baseUsada As NPC_Data = Nothing,
                                           Optional ByRef terminalUsado As UInteger = 0UI,
                                           Optional resHeadParts As ResolucionDeHeadParts = Nothing) As NPC_Data
        Dim politica = lectura.Resuelta(npcFormID)
        Dim raw = politica.Leer(npcFormID)
        If raw Is Nothing Then Return Nothing

        ' ⛔⛔ LA MISMA BASE QUE EL RENDER. Esta funcion es la entrada del HORNEADO, y hasta aca componia
        ' sobre el record CRUDO del NPC: dibujar y hornear arrancaban de records DISTINTOS para el mismo
        ' heredero. Decision del usuario (opcion a): se alinean, asi que el `.dds` de un heredero sale con
        ' la cara que el juego le va a dar.
        ' ⛔⛔ LA HOJA DE LA LISTA NIVELADA. Aca decia que caminaba "con `PrimerHojaDeLista` como
        ' resolvedor" y esa funcion NO EXISTIA: era la cita de un diseno que nunca se escribio. Sin
        ' resolvedor `ProbeCategoryOwn` no puede elegir hoja, devuelve Unresolvable y la base se quedaba
        ' en el record CRUDO -- o sea que para un heredero de lista el horneado partia de OTRO record que
        ' el preview, que si ancla la hoja mostrada.
        ' ⛔ Ahora el llamador puede pasar EL MISMO resolvedor que usa el render. Sin el -la linea de
        ' comandos y el horneado masivo, que no tienen pantalla- se clava la PRIMERA hoja, y eso queda
        ' DECLARADO: es una eleccion de la app para ser determinista, no una ley del motor. Lo que el
        ' motor hace con una lista nivelada como plantilla sigue SIN MEDIR.
        Dim baseHeredada = raw
        If NpcTemplateHelpers.HasTemplateFlag(raw.Record.ConfigurationTemplateFlags,
                                              NPC_TemplateCategory.Traits) Then
            ' ⛔⛔ RONDA 20b: el lector y la hoja salen de LA LECTURA (defaults en `LecturaDeCadena.Resuelta`), no de un
            ' re-parse del plugin escrito aca.
            Dim leer1 = politica.Leer
            Dim hoja As Func(Of NPC_TemplateCategory, UInteger, UInteger) = politica.Hoja
            ' pre-S7 paso 6d (rv-82): la legendaria de la misma politica (LecturaDeCadena.Resuelta) reemplaza la plantilla de la raiz en
            ' toda ranura (P-LTPT, 0x140309DD8..DE0), como en la vista
            Dim probe = NpcTemplateMaterializer.ProbeCategoryOwn(raw, NPC_TemplateCategory.Traits, leer1, hoja,
                                                                 NpcTemplateHelpers.FirmaDeRecord(pluginManager), politica.Legendaria)
            If probe.Source IsNot Nothing Then
                ' ⛔ El TERMINAL sale de aca y viaja al estado del horneado. Sin esto el bake se ponia a
                ' si mismo como fuente de Traits y toda ley cableada sobre ese campo se bifurcaba.
                terminalUsado = probe.Source.Record.FormID
                Dim sombraT = SombraDelTerminal(probe.Source, appliedPresets, pluginManager,
                                                lmSkinTemplateResolver, Nothing, resHeadParts)
                baseHeredada = BaseDeDibujo(raw, sombraT)
            End If
        End If

        ' ⛔ Se DEVUELVE la base ademas del compuesto: el estado del horneado la necesita, y sin ella sus
        ' tres compositores devolvian Nothing.
        ' ⛔ Se llama `baseUsada` y no `baseDeDibujo` porque VB no distingue mayusculas: un parametro
        ' con el nombre de la funcion `BaseDeDibujo` la TAPA, y la llamada de arriba pasa a leerse como
        ' un indexado del parametro.
        baseUsada = baseHeredada
        ' ⛔⛔ LA SEDE DE HEAD PARTS VIAJA TAMBIEN EN ESTA COLA, Y NO VIAJABA.
        ' Acá se pasaba el resolvedor de plantilla de piel y se SOLTABA `resHeadParts`: se reenviaba
        ' doce lineas mas arriba, a `SombraDelTerminal`, y no en el retorno. Y esta es la cola por la
        ' que pasa TODO el horneado -- `EstadoDelHorneado` -> `ResolveOverlaidNpcData` -> acá --, o sea
        ' que el bake componía el reemplazo de head parts de la plantilla de piel de LooksMenu SIN la
        ' sede: justo el agregado silencioso (dos partes del mismo tipo, y gana la primera) que la
        ' guarda de la entrada de `AplicarOverlay` describe.
        ' ⛔ Y NO es un hueco anterior: es una REGRESION DE ESTA OLA. Acá decía que el hueco era
        ' previo a la guarda y que estaba mudo, y es FALSO — medido con
        ' `git show 3bcb408:...NpcRecordOverlay.vb | grep -c resHeadParts` = 0 y con que
        ' `ResolucionDeHeadParts.vb` no existe en 2.2.0: el parámetro no existía en ningún punto
        ' de la cadena. La regresión nació y murió dentro de la ola.
        ' ⛔ CONSECUENCIA QUE IMPORTA: **ningún artefacto horneado por 2.2.0 o anterior está
        ' afectado, no hay nada que re-hornear.** La frase vieja decía lo contrario y hubiera hecho
        ' re-hornear un corpus entero de gusto.
        ' La guarda destapó la regresión haciendo tirar «Build CharGen», que es como lo vio el
        ' usuario. Los dos parámetros sirven a la misma rama y por eso no sirven por separado.
        Return ComponerAutoriaSobre(baseHeredada, npcFormID, appliedPresets, pluginManager,
                                    lmSkinTemplateResolver, resHeadParts:=resHeadParts)
    End Function

    ''' <summary>⛔⛔ LA AUTORIA DEL NPC, COMPUESTA SOBRE UNA BASE QUE YA ESTA ARMADA. Es la cola de
    ''' `ResolveOverlaidNpcData`, sacada a su propia sede.
    ''' <para>Existe porque un repintado caminaba la cadena DOS veces con la MISMA ley: una para dibujar y
    ''' otra para el horneado de cabeza. La segunda no caminaba para COMPONER --componer no camina-- sino
    ''' para armar la BASE, y la base ya viaja en el estado (`RecordBase`). Con esta sede el llamador que
    ''' ya la tiene compone sin caminar, y la ley del medidor de costo --la base se arma UNA VEZ por
    ''' NPC-- pasa a ser cierta para el repintado entero.</para>
    ''' <para>⛔ ES EL MISMO COMPUESTO QUE EL DEL DIBUJO, y aca decia lo contrario: que el de dibujo era
    ''' "el del TERMINAL". Falso -- `OverlayDeDibujo` devuelve `OverlayDeAutoria(RootNpcFormID)` y su propio
    ''' comentario lo dice. Con esa ficcion escrita en tres lugares, el proximo los iba a mantener
    ''' separados a proposito. `AplicarOverlayDeDibujo` DELEGA aca; hay un solo compositor.</para>
    ''' <para>⛔ La herencia NO vive en el overlay sino en la BASE: por eso hornear y dibujar comparten
    ''' compositor y siguen siendo cosas distintas -- lo que cambia es sobre QUE base se compone.</para></summary>
    Public Function ComponerAutoriaSobre(baseHeredada As NPC_Data,
                                         npcFormID As UInteger,
                                         appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset),
                                         pluginManager As PluginManager,
                                         Optional lmSkinTemplateResolver As ResolveLmSkinTemplateDelegate = Nothing,
                                         Optional parseRace As Func(Of PluginRecord, Canon.IRace) = Nothing,
                                         Optional resHeadParts As ResolucionDeHeadParts = Nothing) As NPC_Data
        If baseHeredada Is Nothing Then Return Nothing
        ' ⛔ La pregunta es de AUTORIA y la clave es el propio NPC: escrito, no implicito.
        ' ⛔ La raza EFECTIVA ya no se estampa aca: `AplicarOverlay` la aplica en las DOS ramas. Tenerla
        ' tambien en esta cola era el tercer dueño de la misma ley.
        Return AplicarOverlay(baseHeredada, OverlayDeAutoria(npcFormID, appliedPresets), npcFormID,
                              pluginManager, lmSkinTemplateResolver, parseRace,
                              resHeadParts:=resHeadParts)
    End Function

    ''' <summary>Dos listas de identificadores con el mismo contenido y en el mismo orden.</summary>
    Private Function MismaLista(a As List(Of UInteger), b As List(Of UInteger)) As Boolean
        If a Is Nothing OrElse b Is Nothing Then Return a Is b
        If a.Count <> b.Count Then Return False
        For i = 0 To a.Count - 1
            If a(i) <> b(i) Then Return False
        Next
        Return True
    End Function

    ''' <summary>Resolve an LM SkinTemplate id to its full bundle. Returns Nothing if the id
    ''' isn't loaded. Optional injection so the offline bake path (FaceGenBuilder) can opt out —
    ''' F4SE skin overrides are runtime only and don't apply to baked CharGen output.</summary>
    Public Delegate Function ResolveLmSkinTemplateDelegate(templateId As String) As LmSkinTemplate

    ''' <summary>HDPT.PartType enum values, as defined by the record's own schema. These
    ''' are the values the parser surfaces in Canon.IHdpt.PartType and that the renderer reads via
    ''' state.HeadPartFormIDs lookups — NOT the F4SE runtime BGSHeadPart::Type enum (which uses
    ''' different numbering). Used by ApplyLmHdptReplacement and by MainForm's overlay merge.</summary>
    Public Const HdptPartType_Misc As Byte = 0
    Public Const HdptPartType_Face As Byte = 1
    Public Const HdptPartType_Eyes As Byte = 2
    Public Const HdptPartType_Hair As Byte = 3
    Public Const HdptPartType_FacialHair As Byte = 4
    Public Const HdptPartType_Scar As Byte = 5
    Public Const HdptPartType_Eyebrows As Byte = 6
    Public Const HdptPartType_Meatcaps As Byte = 7
    Public Const HdptPartType_Teeth As Byte = 8
    Public Const HdptPartType_HeadRear As Byte = 9

    ''' <summary>Public wrapper over ApplyLmHdptReplacement so MainForm's overlay merge can call
    ''' the same helper the shadow uses, ensuring identical replacement semantics across both
    ''' code paths. PartType is read from the new HDPT itself (engine-faithful per
    ''' SkinInterface.cpp:292), so callers don't pass a target — the helper figures it out.</summary>
    ''' <param name="res">Ver <see cref="ApplyLmHdptReplacement"/>: obligatoria.</param>
    Public Sub ApplyLmHdptReplacementPublic(headParts As List(Of UInteger), newHdptFormID As UInteger,
                                              res As ResolucionDeHeadParts)
        ApplyLmHdptReplacement(headParts, newHdptFormID, res)
    End Sub

    ''' <summary>Si hay un preset de LooksMenu aplicado a <paramref name="selectedNpcFormID"/>, devuelve una
    ''' copia de <paramref name="raw"/> con los campos de morph y face-tint del preset pisados. Sin preset,
    ''' devuelve <paramref name="raw"/> tal cual.
    ''' <para>El overlay se indexa por el NPC que el usuario SELECCIONÓ, no por el origen de su plantilla:
    ''' así un preset aplicado a un NPC no se filtra a otros que compartan su cadena de templates.</para>
    ''' <para>La sombra arranca como una COPIA DEL RECORD: todo lo que el preset no pisa queda tal cual
    ''' estaba, incluidos los campos que ningún editor toca. Antes se armaba campo por campo, y el que
    ''' alguien se olvidaba de copiar se perdía al guardar — media docena de bugs medidos salieron de
    ''' ahí, y cada uno se tapó agregando una línea más a la lista.</para>
    ''' <para>LA LEY (f4ee <c>CharGenInterface.cpp</c> LoadPreset :269-645, un try/catch por canal): la sombra
    ''' es el estado del motor DESPUÉS de LoadPreset. Cada <c>Has*</c> del preset dice «el motor escribiría este
    ''' canal»; con <c>Has*</c> el canal se REEMPLAZA con lo que el preset trae (aunque sea vacío: el motor hace
    ''' <c>Clear()</c> y recién después <c>Add</c>), y sin <c>Has*</c> (el motor lanzó y el catch lo dejó como
    ''' estaba) se PRESERVA el record. Nada se siembra del record dentro de un canal que el preset reemplaza.
    ''' Los <c>Has*</c> los decide <c>LooksmenuLoader.ParseFile</c> con la tabla de jsoncpp, no esta función.</para>
    ''' <para>Tints: además del <c>Has</c>, el motor valida cada capa contra la RAZA (:512-527) — índice sin
    ''' plantilla ⇒ capa salteada; ColorID sin color en la plantilla ⇒ el primero de la lista; y una conversión
    ''' que lanza en una capa validada vacía el canal entero (:563). Eso lo hace <c>ValidarCapasDeTinteContraLaRaza</c>
    ''' UNA vez al cargar el .json (MainForm.PreviewLooksmenuOverlay), no acá: esta función también recibe capas
    ''' sembradas del record, que en el motor no pasan por LoadPreset.</para>
    ''' <para>FMIN: <c>Morphs.Intensity</c> ausente ⇒ 1.0 es MOTOR (:466-467, para todo actor que no sea el jugador
    ''' :462); la decisión de PRODUCTO es no crear el subrecord cuando vale 1.0 y el record no lo tenía.</para></summary>
    ''' <param name="parseRace">Optional cached RACE parser (NpcRenderContext.ParseRaceCanonCached). When Nothing,
    ''' falls back to a direct <c>Canon.CanonRecords.Race</c> — keeps the offline bake path pure.</param>
    ''' <summary>⛔ «Qué authoreó el usuario para ESTE NPC». La SEDE UNICA del `TryGetValue` crudo
    ''' sobre el diccionario de presets aplicados. Es IDENTIDAD: `appliedPresets(fid)`, sin herencia.
    ''' <para>Existe porque hasta ahora cada call site hacía su propio lookup y la pregunta correcta
    ''' le salía por ACCIDENTE de qué overload le tocaba — y por eso ya divergió sola. Con la pregunta
    ''' NOMBRADA, una divergencia se lee en el renglón y se encuentra con un grep.</para></summary>
    Public Function OverlayDeAutoria(fid As UInteger,
                                     appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset)) _
                                     As LooksmenuLoader.LooksmenuPreset
        If appliedPresets Is Nothing Then Return Nothing
        Dim preset As LooksmenuLoader.LooksmenuPreset = Nothing
        If Not appliedPresets.TryGetValue(fid, preset) Then Return Nothing
        Return preset
    End Function

    ''' <summary>⛔ «Qué se le aplica al DIBUJARLO». La SEDE UNICA de la herencia por el bucket Traits.
    '''
    ''' <para>Se escribe EN TERMINOS de <see cref="OverlayDeAutoria"/> — la llama DOS veces, con el root y con
    ''' el terminal — así el diccionario se toca en un solo lugar y la regla de herencia no duplica la de
    ''' autoría: la usa.</para>
    '''
    ''' <para>Y la combinación es <c>PresetCategoryFilter.Revert</c>, que YA es exactamente la primitiva que
    ''' hace falta: «en <c>p</c>, la categoría <c>cat</c> pasa a valer lo del baseline si lo declara, si no lo
    ''' del record». Acá el baseline es el overlay del TERMINAL y el record es el del TERMINAL. No nace un
    ''' segundo combinador, y los dos casos que parecían necesitar reglas propias cierran solos: «el terminal
    ''' no declara la categoría» = <c>Revert</c> cae al record del terminal, y «sin atajo» = las categorías
    ''' heredables corren SIEMPRE, no sólo cuando el root no trae nada.</para>
    '''
    ''' <para>⛔ El NO heredero devuelve la MISMA INSTANCIA que <see cref="OverlayDeAutoria"/>, no un clon:
    ''' sigue leyendo la bolsa VIVA. Si se le devolviera un clon, los dos Cancel de editor —que reemplazan la
    ''' entrada del diccionario SIN re-renderizar— lo dejarían dibujando con un preset viejo. La decisión sale
    ''' de <paramref name="traitsSourceFid"/>, sin centinela.</para>
    '''
    ''' <para>⚠ <c>Revert</c> marca <c>Has*</c> en <c>p</c> para categorías que el root nunca authoreó. Eso
    ''' NO es un efecto colateral: al DESPRENDER, este preset pasa a ser el overlay de X y ese <c>Has*</c> es
    ''' justamente la posesión buscada. Mientras X hereda, es de sólo lectura.</para></summary>
    ''' <summary>El preset de dibujo de un ESTADO ya resuelto. Es la forma que usan los consumidores: el
    ''' estado trae la respuesta calculada, y el que no hereda cae a la bolsa VIVA de overlays — que es lo que
    ''' hace que un Cancel de editor se vea de inmediato sin re-renderizar.
    ''' <para>⛔ Ningún consumidor deriva herencia por su cuenta. Cuando cada uno preguntaba
    ''' <see cref="OverlayDeAutoria"/> por separado, el mismo NPC se dibujaba distinto según por qué camino se
    ''' hubiera repintado, y encontrarlo pedía acordarse de los nueve sitios.</para></summary>
    ''' <remarks>⛔ Friend y no Public: `NPCVisualState` es Friend, y un miembro Public no puede exponerlo.
    ''' Todos sus consumidores viven en este mismo ensamblado.</remarks>
    Friend Function OverlayDeDibujo(state As MainForm.NPCVisualState,
                                    appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset)) _
                                    As LooksmenuLoader.LooksmenuPreset
        ' ⛔⛔ YA NO HAY "OVERLAY DE DIBUJO" DISTINTO DE LA AUTORIA. La herencia la resuelve LA BASE
        ' (`state.RecordBase`), asi que el preset que se estampa encima es, otra vez, lo que el usuario
        ' authoreo y nada mas. Antes esta funcion revertia las categorias heredables desde el terminal, y eso
        ' PISABA la edicion del usuario: como la puerta del desprendimiento vive en el OK, mientras el editor
        ' estaba abierto el NPC todavia heredaba y el preview no se movia al editar.
        ' ⛔ Se conserva como SEDE —en vez de que cada consumidor llame a `OverlayDeAutoria`— para que el
        ' dia que vuelva a haber una asimetria haya UN lugar donde ponerla.
        If state Is Nothing Then Return Nothing
        Return OverlayDeAutoria(state.RootNpcFormID, appliedPresets)
    End Function

    ''' <summary>⛔⛔ LA SOMBRA DEL TERMINAL: el record de la plantilla con SU PROPIO overlay estampado.
    ''' <para>UNA funcion con TRES lectores —la base del dibujo, el congelado del desprendimiento y el NPC
    ''' Editor— porque las tres tienen que ver EL MISMO terminal. Hoy el editor congela el record CRUDO, y por
    ''' eso un NPC desprendido desde ahi sale con la cara VIEJA de su plantilla cuando el usuario le habia
    ''' cargado un preset a la plantilla en la misma sesion.</para>
    ''' <para>⛔ Que la plantilla tenga edicion pendiente no es una duda canonica: el motor no opina sobre un
    ''' overlay que todavia no se guardo. La ley la pone el contrato de la app, y el aviso del desprendimiento
    ''' ya la dice: «it keeps a copy of what you are seeing now».</para></summary>
    Public Function SombraDelTerminal(terminal As NPC_Data,
                                      appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset),
                                      pluginManager As PluginManager,
                                      resolveLm As ResolveLmSkinTemplateDelegate,
                                      parseRace As Func(Of PluginRecord, Canon.IRace),
                                      Optional resHeadParts As ResolucionDeHeadParts = Nothing) As NPC_Data
        If terminal Is Nothing OrElse terminal.Record Is Nothing Then Return terminal
        Dim delTerminal = OverlayDeAutoria(terminal.Record.FormID, appliedPresets)
        If delTerminal Is Nothing Then Return terminal
        Dim conOverlay = AplicarOverlay(terminal, delTerminal, terminal.Record.FormID,
                                        pluginManager, resolveLm, parseRace,
                                        resHeadParts:=resHeadParts)
        Return If(conOverlay, terminal)
    End Function

    ''' <summary>⛔⛔ LA BASE DEL DIBUJO: el record con el que el juego dibuja a este NPC.
    ''' <para>Es el record PROPIO del heredero con los campos que el bit 0 copia traidos de la plantilla --
    ''' NO el record entero de la plantilla. El bit 0 no copia el record entero: en Skyrim no toca las capas
    ''' de tinte y en Fallout no toca los morfos de region. Medido por el censo de lo que la copia escribe
    ''' en el destino: Fallout escribe 30 desplazamientos y +0x2D8 no esta; Skyrim escribe 23 y +0x260 no
    ''' esta. Mientras la sombra se armaba sobre la plantilla entera, un heredero se dibujaba con canales
    ''' que el motor le deja PROPIOS.</para>
    ''' <para>⛔ Sobre una COPIA, y el bit NO se baja (`soloCopiar`). `root` es la instancia cacheada del
    ''' render: materializar sobre ella le desprenderia el NPC a alguien que solo queria dibujarlo.</para>
    ''' <para>⛔ El que NO hereda recibe SU MISMA INSTANCIA, sin copiar: no hay nada que traer, y copiar
    ''' por las dudas costaria un record por repintado.</para></summary>
    ''' <param name="sombraDelTerminal">El terminal YA con su propio overlay (ver `SombraDelTerminal`): si
    ''' el usuario le cargo un preset a la plantilla, los que heredan de ella tienen que seguirla.</param>
    ''' <summary>⛔ Cuantas veces se armo la base. Lo lee el medidor de costo para exigir la ley de la
    ''' ola: UNA VEZ POR NPC. Con once consumidores armando cada uno la suya, el mismo NPC se dibujaba
    ''' distinto segun por que camino se hubiera repintado -- y eso no lo caza ningun gate de valores, solo
    ''' contar. Se cuenta la ENTRADA, no el camino largo: un llamador que entra y sale por el atajo del no
    ''' heredero tambien es un llamador.</summary>
    Friend LlamadasABaseDeDibujo As Long

    ''' <summary>⛔⛔ EL RECORD EFECTIVO POR BUCKET (panel de detalle, punto 13): una COPIA de <paramref name="npc"/>
    ''' con cada categoria heredada copiada con la ley de `MakeCategoryOwn` en modo `soloCopiar` (no baja bits),
    ''' desde la fuente de la sede unica de cadena (`ResolverCadena`); y encima las banderas efectivas del colapso
    ''' de Skyrim (`BanderasDePlantillaEfectivas`, punto 7).
    ''' <para>⛔ Vive aca y no en el panel: armar un record efectivo con `MakeCategoryOwn` es armar una base, y la
    ''' base tiene sede (HerenciaAlDibujarGate G10a).</para></summary>
    ''' <param name="omitirTraits">True si <paramref name="npc"/> ya trae el bucket Traits resuelto por
    ''' <see cref="BaseDeDibujo"/> (el record compuesto del render): recopiarlo desde el terminal crudo perderia el
    ''' overlay del terminal y la autoria del root.</param>
    ''' <param name="sombraDelTerminal">R7 (ronda 2): el terminal CON su overlay de sesion -- la MISMA
    ''' `SombraDelTerminal` que arma la base del dibujo (`MainForm.SombraDelTerminal`). El bucket Traits se copia de
    ''' ahi y no del terminal crudo: si el usuario le cargo un preset a la plantilla, lo que se ve del heredero es la
    ''' plantilla CON ese preset. Nothing = sin sesion (arneses): el terminal crudo es su propia sombra.</param>
    Public Function RecordEfectivoPorBuckets(npc As NPC_Data,
                                             categorias As IEnumerable(Of NPC_TemplateCategory),
                                             getParsedNpc As Func(Of UInteger, NPC_Data),
                                             hoja As Func(Of NPC_TemplateCategory, UInteger, UInteger),
                                             firmaDe As Func(Of UInteger, String),
                                             omitirTraits As Boolean,
                                             sombraDelTerminal As Func(Of NPC_Data, NPC_Data)) As NPC_Data
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return npc
        Dim ef = npc.Copia()
        For Each cat In categorias
            If omitirTraits AndAlso cat = NPC_TemplateCategory.Traits Then Continue For
            If Not NpcTemplateHelpers.HasTemplateFlag(npc.Record.ConfigurationTemplateFlags, cat) Then Continue For
            Dim r = NpcTemplateMaterializer.ResolverCadena(npc, cat, getParsedNpc, hoja, firmaDe)
            If cat = NPC_TemplateCategory.Traits AndAlso r.Source IsNot Nothing AndAlso sombraDelTerminal IsNot Nothing Then
                Dim sombra = sombraDelTerminal(r.Source)
                If sombra IsNot Nothing Then r.Source = sombra
            End If
            NpcTemplateMaterializer.MakeCategoryOwn(ef, cat, r, soloCopiar:=True)
        Next
        Dim b = NpcTemplateMaterializer.BanderasDePlantillaEfectivas(npc, getParsedNpc, firmaDe)
        If b.Colapso Then
            ef.Record.ConfigurationTemplateFlags = b.TemplateFlags
            ef.Record.ConfigurationFlags = (ef.Record.ConfigurationFlags And Not &H20UI) Or (b.AcbsFlags And &H20UI)
        End If
        Return ef
    End Function

    Public Function BaseDeDibujo(root As NPC_Data, sombraDelTerminal As NPC_Data) As NPC_Data
        Threading.Interlocked.Increment(LlamadasABaseDeDibujo)
        If root Is Nothing OrElse root.Record Is Nothing Then Return root
        If sombraDelTerminal Is Nothing OrElse sombraDelTerminal.Record Is Nothing Then Return root
        If Not NpcTemplateHelpers.HasTemplateFlag(root.Record.ConfigurationTemplateFlags,
                                                  NPC_TemplateCategory.Traits) Then Return root
        Dim copia = root.Copia()
        NpcTemplateMaterializer.MakeCategoryOwn(
            copia, NPC_TemplateCategory.Traits,
            New NpcTemplateMaterializer.TraitsResolution With {
                .Outcome = NpcTemplateMaterializer.MaterializeOutcome.Materialized,
                .Source = sombraDelTerminal},
            soloCopiar:=True)
        Return copia
    End Function



    ''' <summary>⛔ La UNICA función que estampa un preset sobre un record. Es la vieja
    ''' `ApplyPresetOverlayToNpcData` con el LOOKUP SACADO AFUERA: quién pregunta, y con qué clave, es
    ''' decisión del llamador y tiene que estar escrita en su renglón.
    ''' <para>`selectedNpcFormID` sigue siendo parámetro porque adentro se usa más allá del lookup: de
    ''' él sale la RAZA EFECTIVA (`EffectiveRaceResolver`) y el log.</para>
    ''' <para>⛔ El render pasa el ROOT, nunca el terminal: el override de raza es del root.</para></summary>
    ''' <summary>⛔⛔ LA AUTORIA QUE DE VERDAD VA AL ARCHIVO: se le sacan los canales que el NPC TODAVIA
    ''' hereda.
    ''' <para>Como llegan a estar declarados sin ser autoria: el editor proyecta la CATEGORIA ENTERA (si
    ''' tocas algo, va completa), asi que tocar un canal que el bit 0 NO copia declara tambien sus vecinos,
    ''' con los valores que la base trajo de la plantilla. Por valor no difieren, asi que no desprenden -- y
    ''' sin este filtro se escribian al ESP con el bit ARRIBA, donde el motor los pisa al cargar.</para>
    ''' <para>⛔ POR CANAL, con `HeredaElCanal`, que es la MISMA pregunta que usa la puerta del
    ''' desprendimiento. Se escribio una vez por CATEGORIA (`HeredaPorTraits`, que contesta "¿hereda
    ''' ALGUNO?") y eso borraba las dos categorias PARTIDAS enteras: el usuario editaba la intensidad de
    ''' morfo facial en Fallout -o una capa de tinte en Skyrim-, lo veia en el preview, guardaba y lo
    ''' perdia. Dos granularidades para la misma pregunta son dos dueños que se contradicen.</para>
    ''' <para>⛔ Vive ACA y no en el formulario: los cinco gates de guardado no tienen `MainForm`, asi que
    ''' con la ley alla armaban su propio delegado y borrarla entera los dejaba a los cinco en verde.</para>
    ''' <para>El bit se lee de <paramref name="raw"/>, que en el guardado ya paso por la materializacion: si
    ''' el usuario desprendio, el bit esta abajo y la categoria se escribe como corresponde.</para></summary>
    Public Function AutoriaParaGuardado(autoria As LooksmenuLoader.LooksmenuPreset,
                                        raw As NPC_Data, esSse As Boolean) As LooksmenuLoader.LooksmenuPreset
        If autoria Is Nothing OrElse raw Is Nothing OrElse raw.Record Is Nothing Then Return autoria
        If Not NpcTemplateHelpers.HasTemplateFlag(raw.Record.ConfigurationTemplateFlags,
                                                 NPC_TemplateCategory.Traits) Then Return autoria
        Dim enBlanco As New LooksmenuLoader.LooksmenuPreset()
        Dim limpia = LooksmenuLoader.ClonePreset(autoria)
        For Each cat In PresetCategories.AllCategories
            If Not PresetCategories.AppliesToGame(cat, esSse) Then Continue For
            PresetCategoryFilter.PorCanal(cat, esSse,
                                          Sub(nombre, leerCanal, escribirCanal)
                                              If Not PresetCategories.HeredaElCanal(cat, nombre, esSse) Then Return
                                              escribirCanal(limpia, leerCanal(enBlanco))
                                          End Sub)
        Next
        Return limpia
    End Function

    ''' <summary>⛔⛔ LA SOMBRA QUE SE GUARDA: el record que de verdad sale al archivo, compuesto
    ''' UNA sola vez para todos los llamadores.
    ''' <para>Estaba escrita SIETE veces --produccion y seis delegados de gate-- y las seis copias de
    ''' gate salieron mas flojas que la de produccion, asi que los gates median un guardado que no
    ''' existe: sin modo estricto (produccion RECHAZA cuando el preset pide «la piel de la raza» y la
    ''' raza no resuelve; la copia elegia en silencio) y sin resolvedor de plantillas de piel de
    ''' LooksMenu (con `Nothing`, `MaterializeLmTemplateBundleToPreset` se va de largo y el camino
    ''' entero de la plantilla de piel quedaba sin medir, en verde).</para>
    ''' <para>⛔ El modo estricto NO es un parametro aca: es la diferencia entre guardar y dibujar. El
    ''' render no puede rechazar --corre en el hilo de UI sin Try, con ThrowException-- y por eso
    ''' `AplicarOverlay` lo deja como bandera; pero TODO camino de guardado va con la bandera arriba, y
    ''' esta sede es ese camino.</para></summary>
    ''' <param name="ctx">⛔⛔⛔ RONDA 18 (DECISIONES 22, rev-49): LA SEDE UNICA DEL SEXO DEL GUARDADO ES ESTA FUNCION.
    ''' <para>⛔⛔ RONDA 15: el overlay del guardado necesita el sexo EFECTIVO del NPC (ver <see cref="AplicarOverlay"/>).
    ''' El guardado compone sobre el record CRUDO del heredero --`ComposeSaveShadow` parte de `rawNpcSpec.Copia()` y
    ''' `MaterializarCategorias` es no-op sin edicion del editor-- asi que acá el bit propio NO es el efectivo y el
    ''' bundle LM salia con las piezas del sexo equivocado, distinto de lo que mostraba el render.</para>
    ''' <para>⛔⛔ RONDA 16 (rev-43 b): el sexo dejo de tener FALLBACK. Hasta la ronda 15 el parametro era `Boolean?` y
    ''' con `Nothing` esta funcion resolvia el sexo por su cuenta clavando `HojaSinPantalla`, mientras produccion lo
    ''' resolvia con `ctx.HojaDeListaPara` (la hoja ANCLADA del render, 10b): DOS politicas de hoja para la MISMA
    ''' pregunta, y la de los gates no era la de la app. Se paso a pedir el booleano ya resuelto.</para>
    ''' <para>⛔⛔⛔ RONDA 18 (rev-49): PERO ESO DEJO LA LLAMADA A LA SEDE ESCRITA NUEVE VECES — una en produccion y
    ''' OCHO en arneses, todas iguales (`NpcOverrideSaver.SexoEfectivoParaGuardado(d, c)`), y por eso esa funcion tuvo
    ''' que ampliar su superficie a `Public`. Nueve copias de la misma linea son nueve lugares donde puede aparecer
    ''' una DECIMA politica: basta que un llamador arme otro `SaveContext` --sin `HojaDeListaPara` ni `GetParsedNpc`--
    ''' para volver a tener dos respuestas a la misma pregunta, y ninguna prueba lo notaria. Ahora el que llega es el
    ''' `SaveContext`, el sexo se resuelve ACA UNA sola vez por la unica sede, y ningun llamador vuelve a decidirlo.
    ''' <para>⛔ SIGUE SIN FALLBACK: es OBLIGATORIO y no es `Optional`. La politica de hoja (`HojaDeListaPara`) y el
    ''' lector de sesion (`GetParsedNpc`) viajan DECLARADOS en el propio contexto — en produccion los del guardado en
    ''' curso, en un arnes los que ese arnes arma; `Nothing` en esos dos campos es la politica de la app SIN PANTALLA
    ''' y lo dice el `SaveContext`, no esta funcion. Quien no tenga un contexto a mano NO pasa `Nothing`: pide el de
    ''' la sesion a quien sabe armarlo (`MainForm.SombraDeGuardadoParaArnes`).</para>
    ''' <para>⛔⛔ RONDA 19 (rev-51, rev-56): Y EL `PluginManager` SALE DEL MISMO CONTEXTO. Hasta la ronda 18 viajaba DOS veces
    ''' --un parametro `pluginManager` y `ctx.PluginManager`-- y nada obligaba a que fueran el mismo: el sexo se resolvia con
    ''' el del contexto y el overlay se estampaba con el del parametro. Ahora `AplicarOverlay` recibe literalmente
    ''' `ctx.PluginManager` (testigo HerenciaAlDibujarGate G12-l8).</para></para></param>
    Public Function SombraDeGuardado(raw As NPC_Data,
                                     selectedNpcFormID As UInteger,
                                     appliedPresets As Dictionary(Of UInteger, LooksmenuLoader.LooksmenuPreset),
                                     ctx As NpcOverrideSaver.SaveContext,
                                     Optional lmSkinTemplateResolver As ResolveLmSkinTemplateDelegate = Nothing,
                                     Optional parseRace As Func(Of PluginRecord, Canon.IRace) = Nothing) As NPC_Data
        Dim esSse = (Config_App.Current IsNot Nothing AndAlso
                     Config_App.Current.Game = Config_App.Game_Enum.Skyrim)
        ' ⛔ LA UNICA LLAMADA A LA SEDE DEL SEXO EN TODO EL CAMINO DE GUARDADO. No se envuelve en `If ctx Is Nothing`
        ' ni en un `If(...)`: un contexto ausente es un error del llamador y tiene que sonar, no resolverse solo con
        ' una segunda politica de hoja (que es exactamente lo que la ronda 16 saco de acá).
        Dim sexoEfectivoFemale As Boolean = NpcOverrideSaver.SexoEfectivoParaGuardado(raw, ctx)
        Return AplicarOverlay(raw,
                              AutoriaParaGuardado(OverlayDeAutoria(selectedNpcFormID, appliedPresets), raw, esSse),
                              selectedNpcFormID, ctx.PluginManager, lmSkinTemplateResolver, parseRace,
                              estricto:=True, sexoEfectivoFemale:=sexoEfectivoFemale,
                              resHeadParts:=ctx.HeadParts)
    End Function

    ''' <param name="sexoEfectivoFemale">⛔⛔ RONDA 15: EL SEXO CON EL QUE SE ELIGE EL BUNDLE LM (face TXST y
    ''' head/headRear HDPT, SkinInterface.cpp:292-320) ES EL EFECTIVO, no el bit propio del record. El bit 0 FUSIONA
    ''' el ACBS 0x1 desde la plantilla (FO4 0x1406582C5, SSE 0x1403C20E3) y `ActorBase.GetSex` lee el de la base viva
    ''' (FO4 0x14114A680 -> 0x1406448B0), asi que para un heredero el bit propio es letra muerta.
    ''' <para>Nothing = <b>el llamador ya trae la base con el 0x1 fusionado</b> y se lee de ahi: el render y el
    ''' horneado componen sobre <see cref="BaseDeDibujo"/> (que copia el bucket Traits con `MakeCategoryOwn`, y esa
    ''' copia fusiona la palabra ACBS con `TraitsAcbsFlagsMask`), y los dos compositores de cara componen sobre el
    ''' record del TERMINAL, cuyo bit propio ES el efectivo. Con el GUARDADO no valia: parte del record crudo, y por
    ''' eso <see cref="SombraDeGuardado"/> lo resuelve y lo pasa.</para>
    ''' <para>⛔ La ley NO se repite acá: la sede es <c>NpcTemplateMaterializer.SexoEfectivo</c> y esta funcion sólo
    ''' consume el booleano. Resolverla adentro en cada llamada caminaria la cadena otra vez por repintado, y con la
    ''' politica de hoja SIN PANTALLA -- que para una cadena con LVLN puede elegir otra hoja que la anclada del
    ''' render (10b), o sea un segundo dueño.</para></param>
    Public Function AplicarOverlay(raw As NPC_Data,
                                   preset As LooksmenuLoader.LooksmenuPreset,
                                   selectedNpcFormID As UInteger,
                                   pluginManager As PluginManager,
                                   Optional lmSkinTemplateResolver As ResolveLmSkinTemplateDelegate = Nothing,
                                   Optional parseRace As Func(Of PluginRecord, Canon.IRace) = Nothing,
                                   Optional estricto As Boolean = False,
                                   Optional sexoEfectivoFemale As Boolean? = Nothing,
                                   Optional resHeadParts As ResolucionDeHeadParts = Nothing) As NPC_Data
        If raw Is Nothing OrElse raw.Record Is Nothing Then Return raw
        ' ⛔⛔ LA GUARDA VA EN LA ENTRADA, NO EN EL PUNTO DE USO, y eso es lo que cierra la clase.
        ' Estaba escrita adentro del `If lmTemplate IsNot Nothing`, o sea que sólo tiraba para el NPC
        ' que TIENE plantilla de piel de LooksMenu aplicada. Con eso, un llamador que pasa el
        ' resolvedor y se olvida la sede anda perfecto en todas las pruebas y explota en producción
        ' el día que alguien abre el NPC raro. Fue exactamente lo que pasó: el censo de llamadores dio
        ' SIETE que pasan el resolvedor y TRES estaban sin la sede — `BakeAllRunner`,
        ' `MainForm.TryApplyFaceTints` y `MainForm.AplicarOverlayDeDibujo` — y ningún camino se quejó.
        ' Acá arriba, en cambio, tira con el PRIMER NPC que se dibuje o se hornee.
        '   ⛔ Y por eso NO se arregla volviendo `resHeadParts` obligatorio, que es lo primero que se
        ' pide al ver esto: un parámetro obligatorio SE SATISFACE CON `Nothing`. Eso mueve el defecto
        ' de «me olvidé el argumento» a «escribí Nothing para que compile», que es peor porque queda
        ' escrito como una decisión. Lo que cierra la puerta es que los DOS viajen juntos.
        '   Sirven a UNA rama: la plantilla de piel reemplaza head parts POR PartType, y para eso hay
        ' que resolver las que el NPC ya tiene — que pueden ser BORRADORES.
        If lmSkinTemplateResolver IsNot Nothing AndAlso resHeadParts Is Nothing Then
            Throw New InvalidOperationException(
                "AplicarOverlay recibio `lmSkinTemplateResolver` sin `resHeadParts`. Los dos sirven a la " &
                "misma rama -la plantilla de piel de LooksMenu, que reemplaza head parts por PartType- y " &
                "no sirven por separado: sin la sede, el reemplazo se vuelve un agregado silencioso (dos " &
                "partes del mismo tipo, y gana la primera) para cualquier NPC con plantilla de piel " &
                "aplicada. Todos los llamadores que pasan el resolvedor tienen la sede a mano: " &
                "`_resHeadParts` en MainForm, `ctx.HeadParts` en el render y en el horneado.")
        End If
        ' ⛔⛔ COPIA AUNQUE NO HAYA PRESET. Antes devolvia `raw` tal cual, y hay dos llamadores que le
        ' escriben la raza encima ("mutar es seguro porque `raw` es un parse FRESCO"). Con la base del estado
        ' como `raw`, esa premisa deja de valer: la base es COMPARTIDA -- `CloneVisualState` la pasa por
        ' referencia y el horneado despacha en paralelo. Devolver una copia es lo unico ejecutable en VB:
        ' no se puede congelar un objeto, asi que la regla es "nadie recibe la instancia".
        If preset Is Nothing Then
            ' ⛔⛔ LA RAZA EFECTIVA TAMBIEN VA POR ACA. Se estampaba SOLO en la rama con preset,
            ' con la excusa de que "el camino sin preset devuelve `raw` intacto y esa instancia puede ser la
            ' cacheada del ctx". Eso quedo RANCIO en esta misma ola: la linea de abajo devuelve una COPIA
            ' siempre. Con la excepcion viva habia TRES dueños de "aplicar la raza efectiva" --esta rama, la
            ' cola de `ComponerAutoriaSobre` y `FaceTintLayerBuilder`-- y el panel de detalle del record
            ' mostraba la raza CRUDA para un NPC con raza pisada por el editor y sin overlay.
            Dim sinPreset = If(raw Is Nothing, Nothing, raw.Copia())
            If sinPreset IsNot Nothing Then
                Dim rEff = EffectiveRaceResolver
                If rEff IsNot Nothing Then
                    Dim ef = rEff(selectedNpcFormID)
                    If ef <> 0UI AndAlso ef <> sinPreset.Record.Race Then sinPreset.Record.Race = ef
                End If
            End If
            Return sinPreset
        End If

        ' Raza EFECTIVA (record override del editor, ver EffectiveRaceResolver): la sombra la lleva desde el
        ' arranque, y TODO lo que esta función deriva de la raza (seed de head-parts, QNAM del skin-tone,
        ' catálogo de tints) usa la efectiva — sin esto, un NPC con cambio de raza + preset LM sembraba
        ' head-parts/QNAM del catálogo de la raza VIEJA. El camino sin preset devuelve `raw` intacto (arriba):
        ' esa instancia puede ser la cacheada del ctx y NO se muta — los callers que necesitan la raza
        ' efectiva en ese caso la stampan sobre su copia fresca (ResolveOverlaidNpcData, FaceTintLayerBuilder).
        Dim effRaceFid As UInteger = raw.Record.Race
        Dim effResolver = EffectiveRaceResolver
        If effResolver IsNot Nothing Then
            Dim eff = effResolver(selectedNpcFormID)
            If eff <> 0UI Then effRaceFid = eff
        End If

        Dim shadow As New NPC_Data With {
            .Record = raw.Record.Copia(),
            .FormID = raw.FormID,
            .EditorID = raw.EditorID,
            .Game = raw.Game,
            .PluginName = raw.PluginName
        }
        Dim sr = shadow.Record
        If effRaceFid <> 0UI Then sr.Race = effRaceFid

        ' La RACE se parsea UNA vez y acá arriba: la necesitan el WNAM (abajo), el seed de head-parts y
        ' la derivación del QNAM. Antes se parseaba recién en la mitad de la función, y por eso el WNAM
        ' no podía resolver nada y se conformaba con dejar un 0.
        Dim raceRec = If(effRaceFid <> 0UI, pluginManager.GetRecord(effRaceFid), Nothing)
        Dim raceIsValid As Boolean = raceRec IsNot Nothing AndAlso raceRec.Header.Signature = "RACE"
        Dim race As Canon.IRace = Nothing
        If raceIsValid Then
            race = If(parseRace IsNot Nothing, parseRace(raceRec), Canon.CanonRecords.Race(raceRec, pluginManager))
        End If

        ' NPC.WNAM (piel → ARMO). Tres estados del override, y NINGUNO escribe un 0 al archivo:
        '   Nothing    → no se toca el WNAM del record
        '   valor <> 0 → se escribe ese ARMO
        '   valor = 0  → el combo dice «(use RACE default)» ⇒ se resuelve contra la RAZA (abajo).
        '
        ' LA RAZA TIENE TRES ESTADOS, y los tres producen algo DISTINTO y VISIBLE:
        '   declara piel     → se escribe ESA piel, explícita en el archivo.
        '   NO declara piel  → no hay nada que nombrar ⇒ el subrecord NO VA. Es el dato correcto:
        '                      la raza no tiene piel, así que el NPC tampoco.
        '   NO SE PUDO resolver → SE RECHAZA EL GUARDADO. No es un estado del dato: es que falta
        '                      información. Sacar el subrecord «porque el motor igual cae a la raza»
        '                      parece inocuo y NO lo es: dejaría que el MISMO clic produzca dos
        '                      productos según si el mod de la raza estaba cargado al guardar —uno
        '                      CLAVADO a la piel de hoy y otro que sigue a la raza para siempre—, y
        '                      eso lo elegiría el orden de carga, en silencio. Los bytes los decide
        '                      el usuario, y para decidir tiene que enterarse.
        '
        ' ⛔ Antes esto grababa `sr.Skin = 0`, o sea un WNAM presente apuntando a nada. Eso no es un
        ' tercer estado del formato: xEdit declara NPC_\WNAM como [ARMO] SIN NULL en los dos juegos, así
        ' que su validador lo marca «Found a NULL reference, expected: ARMO» y ni siquiera deja
        ' escribirlo a mano — a diferencia de RACE\WNAM, que sí es [ARMO, NULL]. Y no existe en el
        ' ecosistema: medido sobre 175 plugins y 3.482.830 records, CERO referencias nulas en
        ' NPC_/ARMA/ARMO/RACE/HDPT.
        ' La ley de cuál es la piel de una raza es la MISMA que usa el render (CanonInterpretacion.SkinDe),
        ' no una copia.
        If preset.SkinFormIDOverride.HasValue Then
            Dim pielPedida = preset.SkinFormIDOverride.Value
            If pielPedida = 0UI Then
                ' Falta de información, no un estado del dato. Y el rechazo va SÓLO en el camino de
                ' GUARDADO: esta función la comparten el render y el horneado, y ahí tirar cerraba la
                ' app al seleccionar un NPC — `MainForm.LoadNPCOnDemandAsyncFromExisting` la llama en el
                ' hilo de UI, sin Try, y la app corre con UnhandledExceptionMode.ThrowException. En
                ' render/bake se deja el WNAM como está y el resolvedor cae al fallback de siempre: el
                ' preview muestra lo que el record dice HOY, y el guardado se niega a adivinar. No hay
                ' divergencia de producto, porque en ese estado el guardado no produce nada.
                If race Is Nothing Then
                    If estricto Then
                        Throw New InvalidOperationException(
                            $"NPC {raw.FormID:X8} ({raw.EditorID}): the race's skin was requested, but " &
                            $"race {effRaceFid:X8} could not be resolved — its plugin is missing from the load " &
                            "order, or the record it points to no longer exists. Nothing is written: picking for " &
                            "the user which of the two possible representations ends up in the file would be " &
                            "deciding their bytes.")
                    End If
                    GoTo finDelSkin
                End If
                pielPedida = Canon.CanonInterpretacion.SkinDe(race)
            End If
            If pielPedida <> 0UI Then
                sr.Skin = pielPedida
            Else
                sr.QuitarSubrecord("WNAM")
            End If
finDelSkin:
        End If

        ' LM SkinTemplate (F4SE bundle) wins over NPC.WNAM at preview time, mirroring
        ' SkinInterface.cpp:250-332 in Script extenders, Racemenu y Looksmenu/F4SEPlugins/f4ee — ApplyOverride applies the
        ' template's `skin` ARMO + face[gender] TXST + head[gender] HDPT + rear[gender] HDPT.
        ' Skin and face TXST are applied here; head / headRear HDPT replacement is applied below
        ' after the preset HeadParts merge so the bundle sits on top of preset overrides.
        Dim lmTemplate As LmSkinTemplate = Nothing
        If Not String.IsNullOrEmpty(preset.SkinTemplateId) AndAlso lmSkinTemplateResolver IsNot Nothing Then
            lmTemplate = lmSkinTemplateResolver(preset.SkinTemplateId)
            ' ⛔ (Solo FO4: el bundle LM SkinTemplate es de LooksMenu/F4EE.) El WNAM del bundle se escribe TAMBIEN
            ' en un heredero de Traits, aunque el bit 0 lo pise al cargar: FO4 bloque del bit 0 `0x140658380` lee el
            ' WNAM de la plantilla (+0x150) y `0x14065838C` lo copia al NPC (`[r14+0xE8]`, r14 = npc+0x68 ⇒ +0x150).
            ' Se probo no escribirlo (punto 17, 14-sep) y
            ' se REVIRTIO por decision del usuario (15-sep): el estado del horneado lee `Record.Skin` y dejaba de
            ' coincidir con el render, y la siembra de borradores de ARMO por WNAM del guardado dejaba de emitir la
            ' piel de la plantilla LM.
            If lmTemplate IsNot Nothing AndAlso lmTemplate.SkinArmoFormID <> 0UI Then
                sr.Skin = lmTemplate.SkinArmoFormID
            End If
        End If

        ' ⛔⛔ RONDA 15: EL SEXO EFECTIVO. Ver el parametro `sexoEfectivoFemale` -- sin el, el bit de `raw`, que es
        ' el efectivo para todo llamador que compone sobre la base del dibujo o sobre el record del terminal.
        Dim isFemale As Boolean = If(sexoEfectivoFemale.HasValue, sexoEfectivoFemale.Value,
                                     raw.Record.ConfigurationFlagsFemale)

        ' NPC.DOFT (atuendo por defecto → OTFT). Tres estados, igual que WNAM: sin override se preserva;
        ' con valor se escribe; con cero se SACA el subrecord, que es lo que significa "sin atuendo" —
        ' escribir DOFT=0 no es lo mismo y el motor lo leería como una referencia rota.
        If preset.DefaultOutfitFormIDOverride.HasValue Then
            If preset.DefaultOutfitFormIDOverride.Value <> 0UI Then
                sr.DefaultOutfit = preset.DefaultOutfitFormIDOverride.Value
            Else
                sr.QuitarSubrecord("DOFT")
            End If
        End If
        ' NPC.SOFT (atuendo de dormir → OTFT). Mismos tres estados que DOFT.
        If preset.SleepOutfitFormIDOverride.HasValue Then
            If preset.SleepOutfitFormIDOverride.Value <> 0UI Then
                sr.SleepingOutfit = preset.SleepOutfitFormIDOverride.Value
            Else
                sr.QuitarSubrecord("SOFT")
            End If
        End If

        ' FTST (face TXST). PRECEDENCIA, de mayor a menor: plantilla LM > headTexture del preset > el
        ' del record.
        '   1) LM SkinTemplate face[gender] (bundle de F4SE, SkinInterface.cpp:307-313 — ApplyOverride
        '      setea npc->headData->faceTextures). Gana porque es la misma ley que YA aplican sus campos
        '      hermanos del mismo bundle acá: WNAM (pisa el override del preset) y head/headRear HDPT
        '      (más abajo, "post-merge override so the bundle sits on top of preset overrides"). Y sobre
        '      todo: es la del camino de RENDER en NpcStateResolver.vb:160-172, donde el template se
        '      aplica DESPUÉS del preset y gana. Alinear el guardado con el render es lo que mantiene
        '      el WYSIWYG.
        '   2) HeadTextureFormIDOverride del preset — TRES estados: Nothing = el .jslot no trae
        '      `headTexture` y el editor no lo tocó → no participa; <> 0 = override explícito (RaceMenu
        '      skee64 PresetInterface.cpp:158-160, o el picker de Edit Face); = 0 = BORRADO EXPLÍCITO →
        '      no se emite FTST y la cara cae al DefaultFaceTexture de la RAZA / HDPT.TNAM.
        ' El borrado tiene que poder GANARLE al record: por eso el carrier es `UInteger?` y no un
        '      `UInteger` donde 0 significaba a la vez "sin override" y "ninguno" — con el tipo plano,
        '      elegir "(none)" en el picker era indistinguible de no tocar nada.
        '   3) El FTST del record.
        ' UNA SOLA resolución de FTST en toda esta función. Antes había DOS asignaciones y la segunda,
        ' con el override vacío (el caso normal), REVERTÍA el TXST de la plantilla LM.
        Dim headTxstOverride As UInteger? = Nothing
        If lmTemplate IsNot Nothing Then
            Dim genderIdx As Integer = If(isFemale, 1, 0)
            If lmTemplate.FaceTxstFormID(genderIdx) <> 0UI Then headTxstOverride = lmTemplate.FaceTxstFormID(genderIdx)
        End If
        If Not headTxstOverride.HasValue AndAlso preset.HeadTextureFormIDOverride.HasValue Then
            headTxstOverride = preset.HeadTextureFormIDOverride
        End If
        If headTxstOverride.HasValue Then
            If headTxstOverride.Value <> 0UI Then
                sr.HeadTexture = headTxstOverride.Value
            Else
                sr.QuitarSubrecord("FTST")
            End If
        End If

        ' "Is CharGen Face Preset". El editor lo prende o lo apaga para que quede en el plugin; el
        ' render no lo mira, así que no tiene efecto visual.
        ' Por la propiedad del canon y NO por el bit a mano: el número y su máscara estaban copiados en
        ' SEIS lugares de la app, y el que se equivoque de bit no lo dice nadie.
        If preset.IsCharGenFacePreset.HasValue Then
            sr.ConfigurationFlagsIsCharGenFacePreset = preset.IsCharGenFacePreset.Value
        End If

        ' HeadParts: replicate engine wipe + race defaults + preset overrides — PERO SÓLO SI EL PRESET LOS TRAE.
        ' ⚠ DIVERGENCIA CONOCIDA, PENDIENTE DE DECISIÓN DEL USUARIO (D-HeadParts): los dos motores limpian SIEMPRE
        ' (f4ee CharGenInterface.cpp:318-331 `headParts.Clear()` + defaults de raza; skee64 PresetInterface.cpp:131-175
        ' incondicional) y el preset REEMPLAZA por tipo; acá «Has con lista vacía ⇒ record» y «clave ausente ⇒ record».
        ' Hasta esa decisión NO se toca: es la única rama de este Sub que no sigue la ley «Has* = el motor escribe».
        ' Parse RACE ONCE here (cached via parseRace when supplied by the render path; direct parse
        ' on the offline bake path) and reuse for both the HeadParts seed and the QNAM derivation below.
        ' RAZA EFECTIVA (effRaceFid, no la del record): el seed de head-parts y el QNAM salen del catálogo
        ' de la raza que realmente se muestra/hornea.
        ' La RACE ya se parseó arriba (hace falta para el WNAM). Acá sólo se reusa.

        ' EL WIPE SE GATEA POR PRESENCIA (HasHeadPartFormIDs), igual que morphs, tints y weight, Y NO SE
        ' PREPENDE NADA. Las dos mitades importan y las dos vienen de bugs medidos, en FO4 y en SSE:
        '   · Sin el gate: al abrir la app se siembra un preset SINTETICO y VACIO por cada NPC con entrada en el
        '     sidecar, y el wipe corria igual, dejando la sombra con los DEFAULTS DE LA RAZA. Abrir y hornear sin
        '     tocar nada horneaba la cara con el pelo, cejas y ojos de la RAZA en vez de los del NPC.
        '   · Sin sacar el prepend: sembrar los defaults de raza DELANTE de los del preset invierte la
        '     precedencia aguas abajo, porque MergeHeadPartsWithRaceDefaults trata su entrada como el PNAM del
        '     NPC y aplica PRIMERO-GANA por PartType. El prepend no era redundante, era ACTIVAMENTE dañino: el
        '     NIF horneado contradecia al PNAM del ESP y al render, y eso da CARA MARRON en juego.
        ' REGLA UNICA (la del render): la posesion exige CONTENIDO y el preset REEMPLAZA. El relleno por PartType
        ' lo hace el UNICO merge de aguas abajo, que ya siembra la raza en su primer paso, y los dos consumidores
        ' de la sombra pasan por ese merge, asi que nadie pierde los defaults por sacar el prepend.
        Dim headParts As List(Of UInteger)
        If preset.HasHeadPartFormIDs AndAlso preset.HeadPartFormIDs.Count > 0 Then
            headParts = New List(Of UInteger)(preset.HeadPartFormIDs)
        Else
            ' El preset NO toma posesión — o la reclama con la lista VACÍA, que antes caía en la rama de arriba y
            ' dejaba la sombra con SÓLO defaults de raza ⇒ se preservan los head parts del NPC tal cual (lo que ve
            ' el editor y lo que el render debe dibujar). MergeHeadPartsWithRaceDefaults, aguas abajo, ya rellena
            ' los huecos por PartType con los defaults de la raza — los faltantes siguen cubiertos, sin pisar los
            ' propios. (Una lista vacía CON bandera nunca significó "cabeza pelada": daba defaults de raza.)
            Dim propias = raw.Record.PartesDeCabeza()
            If preset.HasHeadPartFormIDs Then
                ' Estado ANÓMALO: alguien reclamó posesión sin contenido. Ya no rompe (cae acá y manda el record),
                ' pero es un fallo silencioso de algún productor de la bandera — Edit Face la enciende
                ' incondicionalmente (EditFace_Form:2119) aunque su seed no haya poblado nada, y hay 4 productores
                ' más (Load LM, Paste, RaceMenuPresetMapper, PresetCategoryFilter). Se loguea para poder ubicarlo
                ' si aparece, en vez de que vuelva a manifestarse como una cara marrón in-game.
                Dim cuantas = propias.Count
                Logger.LogLazy(Function() $"[HEADPARTS] npc=0x{selectedNpcFormID:X8} HasHeadPartFormIDs=True con lista " &
                                          $"VACIA => se preservan los {cuantas} del record (fallback)")
            End If
            headParts = propias
        End If

        ' LM SkinTemplate head / headRear: replace the per-PartType HDPT entry. Mirrors
        ' SkinInterface.cpp:289-303 — npc->ChangeHeadPart(template.head/rear, false, false)
        ' which swaps the existing Face / HeadRear part for the template's. We do it here as a
        ' post-merge override so that the resulting list is "race defaults + preset overrides
        ' + LM bundle". HDPT.Type: 0=Misc, 1=Face, 2=Eyes, 3=Hair, 4=FacialHair, 5=Scar,
        ' 6=Eyebrows, 7=Meatcaps, 8=Teeth, 9=HeadRear.
        ' (Ojo: el enum de C++ de F4SE usa otra numeración — kTypeFace=0, kTypeHeadRear=2 — porque es el
        ' BGSHeadPart::Type de runtime, NO el PartType del record. El parser expone el del record en
        ' Canon.IHdpt.PartType, que es el que se usa acá.)
        If lmTemplate IsNot Nothing Then
            Dim genderIdx As Integer = If(isFemale, 1, 0)
            ' The helper reads each HDPT's own PartType to decide which slot to replace,
            ' so a JSON template that puts (e.g.) a Hair HDPT in "maleHead" replaces the
            ' Hair slot, not Face. Engine-faithful per SkinInterface.cpp:292.
            ' ⛔ La sede ya se exigió EN LA ENTRADA de la función, junto con el resolvedor: ver el ⛔⛔
            ' de arriba. Acá había una guarda equivalente, y estar SÓLO acá era el defecto — esta rama
            ' depende de los DATOS del NPC, así que dejó pasar tres llamadores mal escritos.
            ApplyLmHdptReplacement(headParts, lmTemplate.HeadHdptFormID(genderIdx), resHeadParts)
            ApplyLmHdptReplacement(headParts, lmTemplate.HeadRearHdptFormID(genderIdx), resHeadParts)
        End If
        ' Solo si la lista cambio: reescribirla igual daria los mismos bytes, pero un PNAM en cero -que la
        ' lectura filtra- se perderia al pasar por aca sin que nadie lo haya pedido.
        If Not MismaLista(headParts, raw.Record.PartesDeCabeza()) Then sr.PonerPartesDeCabeza(headParts)

        ' HairColor: el 0 del preset significa "no viene en el JSON, preservar" (es lo que hace el motor:
        ' un form nulo saltea la asignación). Escribirlo CREA el HCLF si el record no lo traía, que es
        ' justo lo que hace falta: sin eso, elegirle un color a un NPC sin HCLF propio se veía en el
        ' preview y desaparecía al guardar.
        If preset.HairColorFormID <> 0UI Then sr.HairColor = preset.HairColorFormID
        ' SSE RaceMenu absolute hair tint (.jslot actor.hairColor). Sidecar-only data — the record has no
        ' field for it — so viaja en la sombra para que el bake y el render resuelvan el MISMO color. Save ESP
        ' lo materializa en un CLFM real (NpcOverrideSaver.MaterializeSseHairColors). Nothing en FO4.
        shadow.SseHairColorRgb = preset.SseHairColorRgb

        ' Weight (CharGenInterface.cpp:476-484): `root["Weight"][i].asFloat()` slot por slot, en orden. Un slot
        ' `Nothing` es un slot en el que el motor LANZÓ (y con él los siguientes: el catch corta el bloque) ⇒ se
        ' preserva el record. El «ausente ⇒ 0,0,0» ya viene resuelto de ParseFile (null ⇒ asFloat 0).
        If preset.WeightThin.HasValue Then sr.PonerPesoDelCuerpo(0, preset.WeightThin)
        If preset.WeightMuscular.HasValue Then sr.PonerPesoDelCuerpo(1, preset.WeightMuscular)
        If preset.WeightFat.HasValue Then sr.PonerPesoDelCuerpo(2, preset.WeightFat)

        ' Morphs.Presets (MSDK/MSDV chargen vertex morphs) — CharGenInterface.cpp:433-460: `morphSetData->Clear()`
        ' (:443) y después `Add` por clave ⇒ REEMPLAZO, nunca fusión con el record. Ésta era la causa de la
        ' «boca anormal» reportada en Nexus: la app sembraba los morfos del record y pisaba encima, y un preset
        ' que no traía la clave del record la dejaba viva. Con `Presets` vacío o null el motor deja el set vacío
        ' (o no lo crea si nunca existió, :437 — mismo resultado: sin MSDK).
        If preset.HasChargenFaceMorphs Then sr.PonerMorfosDeCara(preset.ChargenFaceMorphs)

        ' SSE (Skyrim) head morphs (NAM9 19 floats / NAMA 4 type uints). skee64 ApplyPresetData :179-192 escribe
        ' POSICIONALMENTE `option[i]` / `presets[i]` por cada entrada del archivo: los índices que el preset no cubre
        ' quedan como estaban en el record. `preset.SseNam9`/`SseNama` miden EXACTAMENTE lo cubierto (el mapper y
        ' BuildPresetFromState los dimensionan así) y acá se escriben sólo `Length` entradas.
        ' Record sin NAM9: el motor aloca `faceMorph` con Heap_Allocate (:179-180) sin inicializar — HUECO: la app
        ' escribe los 19 en 0, la misma ley que ya tenía este bloque.
        If preset.HasSseMorphs AndAlso preset.SseNam9 IsNot Nothing Then
            Dim n9 = raw.Record.DeslizadoresDeCara()
            If n9 Is Nothing Then n9 = New Single(SseNam9MorphMap.Nam9SliderCount) {}
            For i = 0 To Math.Min(preset.SseNam9.Length, Math.Min(n9.Length, SseNam9MorphMap.Nam9SliderCount)) - 1
                n9(i) = preset.SseNam9(i)
            Next
            ' Slot 18 (VampireMorph): `option[18]` lo escribe el mismo bucle :188-192 cuando el archivo trae 19
            ' entradas; el mapper lo deja en SseVampireMorph (HasValue = el archivo lo trajo, o es el del propio NPC).
            If preset.SseVampireMorph.HasValue AndAlso n9.Length > SseNam9MorphMap.Nam9SliderCount Then
                n9(SseNam9MorphMap.Nam9SliderCount) = preset.SseVampireMorph.Value
            End If
            sr.PonerDeslizadoresDeCara(n9)
        End If
        If preset.HasSseMorphs AndAlso preset.SseNama IsNot Nothing Then
            ' El relleno es el CENTINELA, no cero: son dos valores distintos y los dos son legitimos.
            ' Con el centinela el motor no aplica nada; con cero aplica la variante "Default" con peso
            ' entero, asi que rellenar con ceros le CAMBIA LA CARA a un NPC que no traia el subrecord.
            ' El vector sale del helper compartido: era la cuarta rama que lo armaba por su cuenta.
            Dim na = raw.Record.PartesDeCara()
            If na Is Nothing Then na = SseNam9MorphMap.DefaultNamaVector()
            For f = 0 To Math.Min(preset.SseNama.Length, Math.Min(na.Length, SseNam9MorphMap.NamaFamilyCount)) - 1
                na(f) = preset.SseNama(f)
            Next
            sr.PonerPartesDeCara(na)
        End If
        ' SSE tint RArrayS (TINI/TINC/TINV/TIAS) — la edición de Face Tints reemplaza la lista entera;
        ' sin edición queda la del record.
        If preset.HasSseTints AndAlso preset.SseTintLayers IsNot Nothing Then
            LooksmenuLoader.EscribirCapasDeTinteSse(sr, preset.SseTintLayers)
        End If
        ' RaceMenu-only per-layer custom tint mask texture (index → path). No ESP home (TINI/TINC/TINV/TIAS carry
        ' no path) → carried on the shadow so the composer (render + bake) composites the custom mask instead of
        ' the RACE layer's default for that index. Absent = the RACE layer's own mask.
        If preset.SseTintTexOverride IsNot Nothing AndAlso preset.SseTintTexOverride.Count > 0 Then
            shadow.SseTintTexOverride = preset.SseTintTexOverride
        End If
        ' SSE (Skyrim) vanilla body weight (NPC.NAM7). Sólo se pisa con el valor editado en Edit Body; en
        ' Fallout 4 el preset nunca lo trae y el subrecord queda como estaba.
        If preset.SseWeight.HasValue Then sr.PonerPesoDeSkyrim(preset.SseWeight.Value)

        ' RaceMenu .jslot sculpt + custom morphs — sidecar-only (el record no tiene dónde). Vienen del preset
        ' para que el resolver de morfos de SSE (BuildFaceMorphPlanFromNam9) los aplique en render y bake.
        shadow.SseSculptHead = preset.SseSculptHead
        shadow.SseSculptParts = preset.SseSculptParts
        shadow.SseCustomMorphs = preset.SseCustomMorphs

        ' Morphs.Values (MRSV) — CharGenInterface.cpp:373-397: el array se CREA sólo si el JSON trae algún valor
        ' (:380-381) y, si existe, se limpia y se reasigna con `Allocate(5)` (:383-384) poniendo los que vinieron
        ' (:387-388). Con lista vacía sobre un record sin MRSV no se crea nada; sobre uno con MRSV queda el
        ' subrecord con los 5 slots «asignados por Allocate» — HUECO: `Heap_Allocate` no inicializa
        ' (GameTypes.h:275-287); la app escribe 0, que es la ley que ya tenía `PonerValoresDeRegionCorporal`.
        If preset.HasBodyMorphValues AndAlso (raw.Record.ValoresDeRegionCorporal().Count > 0 OrElse preset.BodyMorphValues.Count > 0) Then
            sr.PonerValoresDeRegionCorporal(preset.BodyMorphValues)
        End If

        ' Morphs.Regions (FMRI/FMRS) — :399-429: mismo patrón que MSDK, `Clear()` (:409) y `Add` ⇒ REEMPLAZO.
        If preset.HasFaceBoneRegions Then EscribirMorfosDeRegion(sr, preset.FaceBoneRegions)

        ' FMIN — :462-474: `SetFacialBoneMorphIntensity(root["Morphs"]["Intensity"].asFloat())` SIEMPRE que el
        ' bloque no lance (`HasFacialMorphIntensity`). El valor lo decidió ParseFile como el motor (ausente ⇒ 1.0f
        ' :466-467; null ⇒ 0.0; número ⇒ tal cual). DECISIÓN DE PRODUCTO (la única de este canal): el record de un
        ' NPC sin FMIN no lo gana por escribirle 1.0 — el motor no persiste nada y 1.0 es el neutro del campo — se
        ' crea el subrecord sólo cuando el record ya lo tenía o cuando el valor no es el neutro.
        If preset.HasFacialMorphIntensity AndAlso (sr.TieneIntensidadDeMorfoFacial() OrElse preset.FacialMorphIntensity <> 1.0F) Then
            sr.PonerIntensidadDeMorfoFacial(preset.FacialMorphIntensity)
        End If

        ' Tints — :486-566. `HasFaceTintLayers` = el bloque no lanzó antes de tocar `npc->tints`. La lista ya es
        ' el estado del motor: la validación por RAZA (:512-527, ValidarCapasDeTinteContraLaRaza) se aplicó UNA
        ' vez, al cargar el .json (MainForm.PreviewLooksmenuOverlay), sobre las capas que vienen del archivo.
        ' Acá NO se valida: las capas que llegan sembradas del record (Edit Face, Paste Look, categoría no
        ' tickeada) no pasan por LoadPreset en el motor y validarlas las salteaba o les cambiaba el ColorID.
        If preset.HasFaceTintLayers Then EscribirCapasDeTinte(sr, preset.FaceTintLayers)

        ' ⛔⛔ SE DERIVA SIEMPRE QUE SE PUEDA, no solo cuando la autoria toca el tono. Decision del
        ' usuario (09-sep): el editor al grabar el ESP empareja SIEMPRE el tono del cuerpo con el tinte, asi
        ' que el archivo y el preview dicen lo mismo por construccion y no por coincidencia. Antes esto
        ' preguntaba primero si la autoria tocaba el tono (`AutoriaTocaElTono`), y para un no heredero con un
        ' preset que no lo tocaba --un atuendo, un color de pelo-- el archivo conservaba el QNAM crudo.
        ' ⛔ TAMBIEN SE LE ESCRIBE AL HEREDERO, y el usuario decidio que asi sea. El bit 0 le COPIA el
        ' QNAM de su plantilla (SSE 0x1403BE09A, FO4 0x140651552), o sea que el juego IGNORA lo que tenga
        ' escrito y el valor derivado no puede hacer dano; y si algun dia deja de heredar --el usuario le
        ' baja el bit-- el campo ya trae el tono que le corresponde en vez de un crudo viejo. Escribirlo es
        ' lo seguro, no escribirlo deja un campo que solo esta bien por accidente.
        ' ⛔ Queda `raceIsValid` porque sin raza no hay de donde derivar: no es una eleccion, es que no
        ' hay dato. Y si la derivacion no puede resolver, mas abajo se preserva el crudo.
        ' ⛔⛔⛔ NO VALIDADO: ver el aviso largo en `NpcMaterialResolver.ResolveNpcBodySkinToneColor`.
        ' La justificacion de esta guarda comparte premisa con esa rama --que cara y cuerpo del heredero
        ' salen de fuentes distintas-- y esa premisa esta EN DUDA por objecion del usuario.
        ' ⛔⛔ MIENTRAS HEREDA NO SE ESCRIBE EL TONO. El bit 0 le COPIA el QNAM de su plantilla
        ' (`0x1403BE09A` en SSE, `0x140651552` en FO4), asi que el valor que este record tenga lo pisa el
        ' juego al cargar: derivarle uno propio seria escribir un byte muerto. El render, para un heredero,
        ' deriva del tinte de la PLANTILLA y llega al MISMO color, asi que los dos caminos coinciden.
        ' ⛔ Sin esta guarda reaparecia la COSTURA EN EL CUELLO: el heredero de Skyrim no tiene capas
        ' propias --el bit 0 no las copia-- y la derivacion caia al default de su raza.
        Dim heredaElTono As Boolean = NpcTemplateHelpers.HasTemplateFlag(
                                          sr.ConfigurationTemplateFlags, NPC_TemplateCategory.Traits)
        If raceIsValid AndAlso DerivaElQnam(preset, heredaElTono) Then
            ' El ajuste manual del tono del CUERPO entra ACA (y no dentro de la derivacion compartida): este
            ' es el punto donde el QNAM se materializa como campo del record, que es tono de CUERPO por
            ' definicion. El save y el BAKE salen los dos de esta sombra, asi que con una sola linea quedan
            ' alineados con el render. La cara no pasa por aca (compone desde las capas de tinte).
            Dim derivedSkinTone = DeriveSkinToneQnam(shadow, race, isFemale, pluginManager,
                                                     offset:=If(preset Is Nothing, Nothing, preset.SkinToneOffset))
            Dim tintCountLog = FaceTintInputBuilder.CapasAutoradasDelRecord(sr).Count
            If derivedSkinTone.HasValue Then
                sr.PonerIluminacionDeTextura(derivedSkinTone.Value)
                Dim dR = derivedSkinTone.Value.R
                Dim dG = derivedSkinTone.Value.G
                Dim dB = derivedSkinTone.Value.B
                Dim dA = derivedSkinTone.Value.A
                Dim fidLog = raw.FormID
                Logger.LogLazy(Function() $"[QNAM-OVERLAY] fid=0x{fidLog:X8} derived from SkinTone tint: RGBA=({dR},{dG},{dB},{dA}) tintCount={tintCountLog}")
            Else
                Dim crudo = raw.Record.ColorDeIluminacionDeTextura()
                Dim rawLog As String = If(crudo = Color.Empty, "Nothing", $"({crudo.R},{crudo.G},{crudo.B},{crudo.A})")
                Dim fidLog = raw.FormID
                Logger.LogLazy(Function() $"[QNAM-OVERLAY] fid=0x{fidLog:X8} NO derivation — preserving raw QNAM={rawLog} tintCount={tintCountLog}")
            End If
        End If

        Return shadow
    End Function

    ''' <summary>Vuelca al record los morfos por region de cara que trae el preset, reemplazando los que
    ''' tenia. Los valores que el preset no llene quedan en cero, que es el neutro del campo.
    ''' <para>Solo Fallout 4: Skyrim no declara estos subrecords y el volcado no hace nada.</para></summary>
    Private Sub EscribirMorfosDeRegion(npc As Canon.INpc, regiones As Dictionary(Of UInteger, Single()))
        Dim nf = TryCast(npc, Canon.NpcFO4)
        If nf Is Nothing Then Return
        While nf.FaceMorphs.Count > 0
            If Not nf.QuitarFaceMorphs(0) Then Exit While
        End While
        If regiones Is Nothing Then Return
        For Each kv In regiones
            Dim e = nf.AgregarFaceMorphs()
            If e Is Nothing Then Return
            Dim v = kv.Value
            e.FaceMorphIndex = kv.Key
            e.ValuesPositionX = ValorEn(v, 0)
            e.ValuesPositionY = ValorEn(v, 1)
            e.ValuesPositionZ = ValorEn(v, 2)
            e.ValuesRotationX = ValorEn(v, 3)
            e.ValuesRotationY = ValorEn(v, 4)
            e.ValuesRotationZ = ValorEn(v, 5)
            e.ValuesScale = ValorEn(v, 6)
            e.ValuesUnknown = New Byte(7) {}
        Next
    End Sub

    Private Function ValorEn(valores As Single(), i As Integer) As Single
        If valores Is Nothing OrElse i >= valores.Length Then Return 0.0F
        Return valores(i)
    End Function

    ''' <summary>La puerta ÚNICA por la que las capas de tinte de un .json recién parseado pasan a ser estado del
    ''' motor: reemplaza <c>preset.FaceTintLayers</c> por la lista validada contra la raza
    ''' (<see cref="ValidarCapasDeTinteContraLaRaza"/>). No hace nada si el bloque Tints lanzó
    ''' (<c>HasFaceTintLayers = False</c>: el motor no tocó las capas). La llaman MainForm.PreviewLooksmenuOverlay
    ''' al cargar y el gate PresetCargaEstadoMotorGate por la misma puerta.</summary>
    Public Sub ValidarTintsDelArchivo(preset As LooksmenuLoader.LooksmenuPreset,
                                      race As Canon.IRace, isFemale As Boolean,
                                      pluginManager As PluginManager, npcFormID As UInteger)
        If preset Is Nothing OrElse Not preset.HasFaceTintLayers OrElse preset.FaceTintLayers Is Nothing Then Return
        preset.FaceTintLayers = ValidarCapasDeTinteContraLaRaza(preset.FaceTintLayers, race, isFemale, pluginManager, npcFormID)
    End Sub

    ''' <summary>La validación por RAZA que LoadPreset hace capa por capa (f4ee CharGenInterface.cpp:512-527),
    ''' sobre las capas que ParseFile ya ordenó (TintOrder :537-556):
    ''' <list type="bullet">
    ''' <item>:512-513 <c>chargenData->GetTemplateByIndex(keyValue)</c> nulo ⇒ la capa NO se crea (salteada).
    ''' El catálogo es el del compositor (<c>LmCustomTintLoader.Fusionar</c>: RACE + tints custom de LooksMenu,
    ''' que LM registra en el mismo <c>chargenData</c>) y se busca por <c>Option.Index</c>
    ''' (<c>TintesEfectivos.BuscarOpcion</c>).</item>
    ''' <item>:519-529 recién con plantilla válida el motor lee Color/ColorID/Percent; si alguno lanza, el catch
    ''' de :563 corta el bloque con <c>npc->tints</c> YA limpiado (:498) y el <c>tintMap</c> local perdido ⇒ el
    ''' actor queda SIN NINGUNA capa (<see cref="LooksmenuLoader.CapaDeTintePreset.ConversionFallida"/>).</item>
    ''' <item>:520-527 sólo paleta: <c>GetColorDataByID(SInt16 → UInt16)</c> compara contra
    ''' <c>ColorData.colorID</c> (GameCustomization.h:124 = TTEC TemplateIndex); sin match ⇒ <c>colors[0].colorID</c>;
    ''' sin colores ⇒ 0. El Color del JSON se conserva tal cual (:519 no depende del ColorID).</item>
    ''' </list>
    ''' Sin raza resuelta (plugin ausente) o fuera de FO4 el motor no llega acá; la app no puede validar y
    ''' deja las capas como vinieron — es el mismo criterio de «lo que no se puede resolver, se preserva» y
    ''' el comportamiento que ya tenía. Se loguea.
    ''' <para>Se llama UNA vez por carga de .json, sólo sobre las capas que vienen del ARCHIVO
    ''' (MainForm.AjustarPresetAlSexoDelDestino con <c>validarTintes:=True</c>, que es el Load, y con la categoría
    ''' Tints tickeada). No se llama desde el overlay por sombra: ahí llegan también capas sembradas del record
    ''' (Edit Face, categoría no tickeada), que en el motor no pasan por LoadPreset. Es idempotente: una lista ya
    ''' validada sale igual.</para>
    ''' <para>⛔ RONDA 15 (DECISIONES 15b REFINADO, 15-sep): el PASTE ya NO pasa por acá. Es una copia INTERNA entre
    ''' dos NPC de la sesión, no un `LoadPreset`; del destino sale sólo el sexo, y sólo para la plantilla de piel LM.
    ''' MEDIDO en la ronda 14: validar al pegar cambiaba las capas también entre NPC del MISMO sexo (el portapapeles
    ''' trae <c>TemplateColorIndex=-1</c> y salían con el ColorID del primer color de la plantilla).</para></summary>
    Public Function ValidarCapasDeTinteContraLaRaza(capas As IEnumerable(Of LooksmenuLoader.CapaDeTintePreset),
                                                      race As Canon.IRace, isFemale As Boolean,
                                                      pluginManager As PluginManager,
                                                      npcFormID As UInteger) As List(Of LooksmenuLoader.CapaDeTintePreset)
        Dim salida As New List(Of LooksmenuLoader.CapaDeTintePreset)
        If capas Is Nothing Then Return salida
        If TryCast(race, Canon.RaceFO4) Is Nothing Then
            For Each c In capas
                If c IsNot Nothing Then salida.Add(c)
            Next
            Dim cuantas = salida.Count
            Logger.LogLazy(Function() $"[TINTS-OVERLAY] npc=0x{npcFormID:X8} raza no resuelta o no-FO4: {cuantas} capas sin validar")
            Return salida
        End If

        Dim grupos = LmCustomTintLoader.Fusionar(race, isFemale, pluginManager)
        Dim salteadas = 0
        For Each c In capas
            If c Is Nothing Then Continue For
            Dim opcion = grupos.BuscarOpcion(c.Index)
            If opcion Is Nothing Then
                salteadas += 1
                Continue For
            End If
            If c.ConversionFallida Then
                Dim idx = c.Index
                Logger.LogLazy(Function() $"[TINTS-OVERLAY] npc=0x{npcFormID:X8} capa 0x{idx:X} con Color/ColorID/Percent no convertible => el motor lanza: canal de tints VACIO")
                salida.Clear()
                Return salida
            End If
            Dim capa = LooksmenuLoader.CloneFaceTintLayer(c)
            If capa.Discriminator = 1US Then
                Dim colorId16 As UShort = CUShort(capa.TemplateColorIndex And &HFFFF)
                Dim colores = If(opcion.TemplateColors, New List(Of ColorDeTinteEfectivo))
                If Not colores.Any(Function(t) t.TemplateIndex = colorId16) Then
                    Dim primero As Integer = If(colores.Count > 0, CInt(colores(0).TemplateIndex), 0)
                    ' `palette->colorID` es SInt16 (GameCustomization.h:221): el UInt16 del catálogo se guarda con
                    ' truncación con signo.
                    capa.TemplateColorIndex = If(primero >= &H8000, primero - &H10000, primero)
                End If
            End If
            salida.Add(capa)
        Next
        If salteadas > 0 Then
            Dim n = salteadas
            Logger.LogLazy(Function() $"[TINTS-OVERLAY] npc=0x{npcFormID:X8} {n} capas con indice sin plantilla en la raza: salteadas")
        End If
        Return salida
    End Function

    ''' <summary>Vuelca al record las capas de tinte de cara que trae el preset, en ese orden y
    ''' reemplazando las que tenia. El color y la posicion en la paleta solo se escriben en las capas de
    ''' PALETA: en las de conjunto de texturas esos bytes son otra cosa.
    ''' <para>Solo Fallout 4.</para></summary>
    Private Sub EscribirCapasDeTinte(npc As Canon.INpc, capas As IEnumerable(Of LooksmenuLoader.CapaDeTintePreset))
        Dim nf = TryCast(npc, Canon.NpcFO4)
        If nf Is Nothing Then Return
        While nf.FaceTintingLayers.Count > 0
            If Not nf.QuitarFaceTintingLayers(0) Then Exit While
        End While
        If capas Is Nothing Then Return
        For Each c In capas
            If c Is Nothing Then Continue For
            Dim e = nf.AgregarFaceTintingLayers()
            If e Is Nothing Then Return
            e.IndexDataType = c.Discriminator
            e.LayerIndex = c.Index
            e.DataValue = CByte(Math.Max(0, c.Value))
            If c.Discriminator <> 1 Then
                ' ⛔⛔ EL RECORTE ES SOLO PARA EL DISCRIMINADOR 2, Y LA LEY LA PONE EL ESQUEMA, no yo: el
                ' enumerado del `TETI` nombra los valores --`FmtFO4.F157` = {0: "", 1: "Value/Color", 2: "Value"}--,
                ' o sea que el formato DECLARA que la capa de tipo 2 lleva unicamente la intensidad. Del 0 no
                ' declara nada, y el discriminador no viene acotado: sale del "Type" de un .json de LooksMenu del
                ' usuario (`LooksmenuLoader`), asi que puede llegar cualquier UInt16.
                ' ⛔ Por eso la condicion es `= 2` y no `<> 1`: recortar todo lo que no sea paleta seria escribir
                ' una ley mas ancha que la medicion (el censo cubre el 2: 8.444 capas en vanilla, todas de 1 byte)
                ' y mas ancha que lo que el esquema declara. Un tipo desconocido se va como hasta ahora.
                ' ⚠️ ANOTADO, no arreglado: ese enumerado lo DECLARA el esquema y NINGUNA sede lo consulta -- hay
                ' 11 copias a mano del `1` y del `2` entre `FaceTintInputBuilder`, este archivo, `EditFace_Form`
                ' (el productor) y `MainForm`. Hoy las 11 coinciden; el dia que el formato declare un tercer tipo
                ' se tocan 11 renglones. La sede unica seria preguntarle a `FmtFO4.F157`.
                If c.Discriminator <> 2 Then Continue For
                ' ⛔⛔ LA CAPA DE TIPO 2 SE VA CON EL `TEND` DE UN BYTE, que es lo que trae el juego.
                ' MEDIDO sobre el orden de carga completo (4.365 NPC_, 15.164 capas): las capas de conjunto de
                ' texturas tienen el `TEND` de 1 byte --solo la intensidad-- en TODO vanilla (8.444), y el unico
                ' plugin que las tiene de 7 es el que escribe esta app (110). Esos 6 bytes no son "otra cosa":
                ' no existen en el corpus. Salian porque crear un struct lo crea con todos sus miembros, opcionales
                ' incluidos, y el `TEND` declara `Color` y `Template Color Index` como `OptionalFrom(1)`.
                ' ⛔ El recorte se pide EXPLICITO y solo acá: la regla de nacimiento de los structs NO se toca
                ' --hacerlo global dejaba a las capas de PALETA sin color y a las entradas nuevas de lista nivelada
                ' sin `Count` ni `Chance None`, las dos en silencio--. Ver `WbEdit.RecortarColaOpcional`.
                ' ⛔ HACIA ADELANTE Y NADA MAS: los 110 layers de 7 bytes que esta app ya escribio en plugins
                ' de terceros NO se migran. Decision del USUARIO el 20-sep ("No reparacion. Para adelante"), que
                ' es de quien son los bytes. El unico ESP afectado del equipo --`Manolo_Replacers.esp`-- se
                ' reparo a mano por empalme de bytes y se instalo con backup fechado; no hay --y no se pidio--
                ' ninguna pasada automatica que abra plugins ajenos a recortarles capas. El que abra uno viejo
                ' con xEdit y vea `TEND` de 7 bytes en una capa de tipo 2 esta viendo esto, no un defecto vivo.
                Canon.WbEdit.RecortarColaOpcional(e.Node.ByFieldPath("Layer\TEND\Data"))
                Continue For
            End If
            If c.Color <> Color.Empty Then
                e.ColorRed = c.Color.R
                e.ColorGreen = c.Color.G
                e.ColorBlue = c.Color.B
            End If
            ' ⛔⛔ EL INDICE SE ESCRIBE SIEMPRE, -1 INCLUIDO. Decision del usuario (20-sep), y el defecto que
            ' cierra estaba MEDIDO: con `If c.TemplateColorIndex >= 0` la capa de color PROPIO (indice -1) no
            ' escribia nada y el campo quedaba en el CERO que le puso `CreateDefault` al materializar el `TEND`
            ' --no ausente: cero--. Y cero no es neutro: con indice >= 0 el motor pinta la capa con el color de la
            ' PLANTILLA (el CLFM de la RACE) y no con el TEND del NPC (`FaceTintPaletteResolver
            ' .ResolvePaletteLayerEffective`, Step 1 contra Step 2), asi que la cara CAMBIABA al recargar.
            ' ⛔ Y -1 es lo que trae el juego, no una invencion: censo del orden de carga completo (4.365 NPC_,
            ' 15.164 capas) -- las capas de paleta traen el `TEND` de 7 bytes SIEMPRE, y el custom viaja como
            ' `0xFFFF` en el s16. La capa 1156 del vanilla `0x00002CB2` (MoeCronin) es una de ellas.
            ' ⛔ NO se toca la PRESENCIA de los campos: sacarla borra el subrecord ENTERO --`QuitarCampo` sube
            ' hasta el subrecord y lo quita-- y la capa se queda sin intensidad ni color. Medido con una sonda
            ' sobre la propia Base_Library: `TEND.bytes=-1` tras pedir "indice ausente".
            e.DataTemplateColorIndex = CShort(c.TemplateColorIndex)
        Next
    End Sub

    ''' <summary>EL PREDICADO UNICO DEL RECALCULO DEL QNAM (gd-12 §10.2.4, decision del usuario gd12-08: «siempre que haya edicion,
    ''' como hoy»): se recalcula el tono del cuerpo desde la capa cuando hay un overlay de autoria CUALQUIERA -tambien el vacio que
    ''' instala elegir un atuendo- y el NPC no hereda el tono (bit Traits: el juego le copia el QNAM de su plantilla, SSE
    ''' 0x1403BE09A, FO4 0x140651552). Es la condicion con que <see cref="AplicarOverlay"/> escribe el QNAM derivado (guardado y
    ''' bake), y con la que la vista previa de Skyrim SE elige entre el QNAM que carga el juego y el derivado
    ''' (NpcMaterialResolver.ResolveNpcSkinToneCore): vista previa y guardado no pueden separarse.</summary>
    Public Function DerivaElQnam(autoria As LooksmenuLoader.LooksmenuPreset, heredaElTono As Boolean) As Boolean
        Return autoria IsNot Nothing AndAlso Not heredaElTono
    End Function

    ''' <summary>Derive the effective QNAM (TextureLightingColor) from the NPC's slot-12 SkinTone
    ''' tint layer. Returns Nothing when no such layer exists or its palette doesn't resolve. The
    ''' returned Color packs RGB from the palette CLFM and A from tl.Value (the layer's percent,
    ''' scaled to 0..255) — same shape MainForm.ResolveNpcSkinToneColor consumes. Single source of
    ''' truth shared by render (preview) and save (NpcRecordOverlay) so the two never drift.
    ''' <para>The Slot enum value is a schema-defined field name,
    ''' <summary>⛔ Deriva el tono del cuerpo de las capas de tinte del record que se le pasa.
    ''' <para>⛔ ACA HABIA UN DOC QUE DESCRIBIA UNA GUARDA QUE NO EXISTE: decia que sin capas propias
    ''' devolvia Nothing. Puse esa guarda, la saqué --el default de la raza ES el tinte efectivo de un
    ''' record que no declara capas, y es con el que se compone su cara-- y me olvidé de sacar el texto.
    ''' Un comentario que promete una guarda inexistente es peor que no tener comentario: el proximo
    ''' lector la da por vigente. Lo cazó el revisor.</para>
    ''' <para>Sin capa de tono autoreada NO devuelve Nothing: `MergeTintLayersWithRaceDefaults` (FO4) y
    ''' `ResolveSkinToneQnam` (SSE) completan con los defaults de la RAZA. Eso es correcto para un
    ''' record cuya cara se compone de si mismo; NO lo es para un heredero, y por eso el llamador del
    ''' cuerpo resuelve antes de que record hay que derivar.</para></summary>
    Public Function DeriveSkinToneQnam(npc As NPC_Data, race As Canon.IRace, isFemale As Boolean, pluginManager As PluginManager,
                                       Optional raceFormIDOverride As UInteger = 0UI,
                                       Optional offset As SkinToneQnamOffset = Nothing) As Nullable(Of Color)
        If npc Is Nothing OrElse npc.Record Is Nothing Then Return Nothing
        ' SSE (Skyrim): no slot-12; the skin tone is the RACE tint layer whose TINP mask type == 6, with the
        ' intensity FOLDED into the QNAM colour (SSE QNAM has no alpha). Game-gated so FO4 stays byte-identical.
        ' This single source of truth feeds both the save-overlay QNAM (above) and the render body (via
        ' ResolveNpcSkinToneColor), so face and body match on SSE.
        If Config_App.Current IsNot Nothing AndAlso Config_App.Current.Game = Config_App.Game_Enum.Skyrim Then
            If npc Is Nothing Then Return Nothing
            ' Raza EFECTIVA cuando el caller la tiene (state.RaceFormID); npc.RaceFormID puede ser el raw
            ' cacheado con la raza vieja tras un cambio de raza sin preset aplicado.
            Dim raceFid = If(raceFormIDOverride <> 0UI, raceFormIDOverride, npc.Record.Race)
            Return SseFaceTintComposer.ResolveSkinToneQnam(pluginManager, npc, race, raceFid, isFemale, offset)
        End If

        If npc Is Nothing OrElse race Is Nothing Then Return Nothing

        ' Iterar las capas MERGED (autoradas + defaults HEREDADOS de RACE), NO solo npc.FaceTintLayers.
        ' Asi el skin-tone HEREDADO (slot-12 que el NPC no autora) tambien resuelve -> el render (uniform
        ' albedo*=tintColor) y el save lo toman SIN tener que materializarlo en Face Edit. El heredado se
        ' comporta identico a uno autorado: MergeTintLayersWithRaceDefaults ya pone Color=CLFM y
        ' Value=Alpha*100 del TemplateColor por el indice TTED. Ver [[50-facetint-leyes-y-compositor]].
        Dim tintGroups = LmCustomTintLoader.Fusionar(race, isFemale, pluginManager)
        Dim merged = FaceTintInputBuilder.MergeTintLayersWithRaceDefaults(npc.Record, tintGroups, pluginManager)

        For Each tl In tintGroups.CapasDelSlot(merged, TintSlot.SkinTone)
            If tl.Discriminator <> 1 Then Continue For   ' Palette only — color source for skin tone

            If tl.Color <> Color.Empty Then
                ' Ajuste manual del tono del CUERPO: se suma sobre el color de la paleta y sobre la opacidad de
                ' la capa, los dos normalizados a [0..1] = el dominio del dato (el QNAM en disco son FLOATS; el
                ' byte es la cuantizacion de ESTA funcion, no la unidad del campo). En FO4 la intensidad ES el
                ' alpha del QNAM -la opacidad del soft-light del cuerpo- asi que va derecho ahi; en SSE no hay
                ' alpha y la rama de arriba la pliega en el color con el seed y la convencion de la config.
                ' Con offset Nothing/cero la aritmetica es la de antes byte a byte.
                Dim r01 As Double = CDbl(tl.Color.R) / 255.0R
                Dim g01 As Double = CDbl(tl.Color.G) / 255.0R
                Dim b01 As Double = CDbl(tl.Color.B) / 255.0R
                Dim a01 As Double = SkinToneQnamOffset.Clamp01(CDbl(tl.Value) / 100.0R)
                If offset IsNot Nothing AndAlso Not offset.IsZero Then
                    offset.ApplyToRgb01(r01, g01, b01)
                    a01 = offset.ApplyToIntensity01(a01)
                End If
                Return Color.FromArgb(CInt(Math.Round(a01 * 255.0R)),
                                      CInt(Math.Round(r01 * 255.0R)),
                                      CInt(Math.Round(g01 * 255.0R)),
                                      CInt(Math.Round(b01 * 255.0R)))
            End If
        Next

        Return Nothing
    End Function

    ''' <summary>Replace the entry in <paramref name="headParts"/> whose PartType matches the
    ''' new HDPT's PartType, with <paramref name="newHdptFormID"/>. PartType is READ from the new
    ''' HDPT itself — we do NOT assume "head=Face" or "headRear=HeadRear". This matches engine
    ''' behaviour: F4SE's <c>SkinInterface.cpp:292</c> calls <c>npc->ChangeHeadPart(headPart, ...)</c>
    ''' which internally uses <c>headPart->type</c> as the target slot, not a hardcoded category.
    ''' So a JSON template that puts a Hair HDPT in "maleHead" replaces the Hair slot, not Face.
    ''' If no entry of that PartType exists in <paramref name="headParts"/>, the new HDPT is
    ''' appended (mirrors engine post-AddHeadPart fallthrough).</summary>
    ''' <param name="res">La sede de resolución de head parts. OBLIGATORIA acá: esta función clasifica
    ''' por <c>PartType</c> las entradas que el NPC YA tiene para encontrar la del mismo tipo y
    ''' reemplazarla, y esas entradas pueden ser BORRADORES. Resolviéndolas contra el
    ''' <c>PluginManager</c> pelado, un borrador daba <c>Nothing</c>, el <c>Continue For</c> lo saltaba,
    ''' y el head part de la plantilla se AGREGABA sin reemplazar nada: dos partes del mismo tipo en la
    ''' lista, y <c>ganador(0)</c> se queda con la primera ⇒ la plantilla no aplicaba y nada lo decía.</param>
    Private Sub ApplyLmHdptReplacement(headParts As List(Of UInteger), newHdptFormID As UInteger,
                                        res As ResolucionDeHeadParts)
        If newHdptFormID = 0UI Then Return
        If res Is Nothing Then
            Throw New ArgumentNullException(NameOf(res),
                "La plantilla de piel de LooksMenu reemplaza head parts POR PartType, y para eso hay que " &
                "resolver las que el NPC ya tiene — que pueden ser borradores. Sin la sede, el reemplazo " &
                "se convierte en un agregado silencioso.")
        End If
        ' ⛔ UNA SOLA PREGUNTA, A LA SEDE. Acá había tres líneas: `GetRecord`, «no resuelve por
        ' ninguna de las dos vías» y «existe pero no es HDPT». La sede ya contesta las dos cosas
        ' —su lector chequea la firma y devuelve Nothing—, así que las tres colapsan en una. Lo de
        ' antes era la guarda vieja CONSERVADA al lado de la nueva: un modo legacy «para no romper»,
        ' que es justo lo que este workspace prohíbe. Y con eso el parámetro `pluginManager` queda
        ' sin uso en esta función, así que SE VA — dejarlo sería decirle al llamador que hace falta.
        If res.Hdpt(newHdptFormID) Is Nothing Then Return

        ' Read the target PartType from the NEW HDPT — engine-faithful (engine reads
        ' headPart->type for the slot lookup, doesn't accept it as an argument).
        Dim targetPartType As Integer
        Try
            ' Por la sede: el head part que ENTRA también puede ser un borrador (un template propio).
            Dim newHdpt = res.Hdpt(newHdptFormID)
            targetPartType = newHdpt.TipoDeParte()
        Catch ex As Exception
            Logger.LogLazy(Function() $"[LM-HDPT-REPLACE] HDPT 0x{newHdptFormID:X8} parse failed; replacement skipped: {ex.GetType().Name}: {ex.Message}")
            Return
        End Try
        ' PartType=0 (Misc) is freestanding (extras like eyelashes, AO meshes) — those don't
        ' replace anything, they just accumulate. Add as freestanding.
        If targetPartType = 0 Then
            If Not headParts.Contains(newHdptFormID) Then headParts.Add(newHdptFormID)
            Return
        End If

        ' Find the index of the existing HDPT of the same PartType. Walk from the front; if
        ' multiple exist (shouldn't happen for vanilla NPCs but mods may inject) we replace the
        ' first and remove the rest to mirror engine post-Add (one slot per PartType).
        Dim replaceIdx As Integer = -1
        Dim removalIndices As New List(Of Integer)
        For i = 0 To headParts.Count - 1
            Try
                ' ⛔ Por la SEDE y sin el pre-chequeo del record: acá estaba el defecto. Un FormID de
                ' BORRADOR no tiene record en el orden de carga, así que el `If r Is Nothing … Continue
                ' For` lo saltaba y la entrada del mismo tipo no se reemplazaba nunca.
                Dim hd = res.Hdpt(headParts(i))
                If hd Is Nothing Then Continue For
                If hd.TipoDeParte() = targetPartType Then
                    If replaceIdx < 0 Then
                        replaceIdx = i
                    Else
                        removalIndices.Add(i)
                    End If
                End If
            Catch
            End Try
        Next

            If replaceIdx >= 0 Then
                headParts(replaceIdx) = newHdptFormID
                ' Remove back-to-front so indices stay valid.
                For j = removalIndices.Count - 1 To 0 Step -1
                    Dim idx = removalIndices(j)
                    ' El duplicado EXACTO del que acabamos de poner se saca SIEMPRE (decision 2:
                    ' colapsar repetidos, como el CK). Si no, saltear el borrado para un tipo que
                    ' acumula dejaria el MISMO FormID dos veces, y es PUNTO FIJO: una segunda pasada
                    ' tampoco lo colapsa, y MismaLista da False => se escribe el PNAM duplicado.
                    If headParts(idx) = newHdptFormID OrElse Not Canon.SlotAcumulaVarios(targetPartType) Then
                        headParts.RemoveAt(idx)
                    End If
                Next
            Else
                headParts.Add(newHdptFormID)
            End If
    End Sub

    ''' <summary>Single source of truth for "the preset must reflect the LM template's bundle,
    ''' not just the id". Materializes <paramref name="preset.SkinTemplateId"/>'s head + headRear
    ''' HDPT swaps into <paramref name="preset.HeadPartFormIDs"/> and marks
    ''' <c>HasHeadPartFormIDs=True</c>, so any downstream consumer (Save ESP writer, Edit Face
    ''' seed, Copy Look snapshot) sees the same picture the live render already shows via
    ''' <see cref="ApplyPresetOverlayToNpcData"/>.
    '''
    ''' Idempotent: HDPTs already present in the list are NOT duplicated. Safe to call multiple
    ''' times on the same preset.
    '''
    ''' Called by every path that touches a preset whose <c>SkinTemplateId</c> is set:
    ''' • Load LooksMenu (after parsing the JSON).
    ''' • Copy Look (BuildPresetFromState, after copying SkinTemplateId from overlay).
    ''' • Edit Face seed (so the user sees the HDPTs the LM template injected).
    ''' • EditBody combo handler (when the user picks a template from the dropdown).
    ''' No-op when SkinTemplateId is empty or the resolver doesn't find the template.</summary>
    ''' <param name="baseParaSembrar">⛔⛔ El record del que sacar la lista COMPLETA de head parts si esta
    ''' inyeccion es la que toma posesion de la categoria.
    ''' <para>Inyectar dos piezas y prender `Has*` sobre una lista que NO estaba declarada deja al preset
    ''' diciendo «mis head parts son estas DOS». Antes no se notaba porque el filtro sembraba la lista
    ''' entera; desde que lo que el usuario no tilda queda SIN declarar, la lista llega vacia y el resultado
    ''' es un NPC con dos piezas y el resto rellenado con los defaults de la RAZA -- pelo y ojos cambiados
    ''' por cargar un preset con «Face parts» destildado.</para>
    ''' <para>⛔ «Inyectar encima de lo que hay» exige que lo que hay este materializado. Nothing = el
    ''' llamador no tiene de donde sembrar; ahi se conserva la conducta vieja y queda dicho.</para></param>
    Public Sub MaterializeLmTemplateBundleToPreset(preset As LooksmenuLoader.LooksmenuPreset,
                                                    isFemale As Boolean,
                                                    resolver As ResolveLmSkinTemplateDelegate,
                                                    Optional baseParaSembrar As NPC_Data = Nothing)
        If preset Is Nothing Then Return
        If String.IsNullOrEmpty(preset.SkinTemplateId) Then Return
        If resolver Is Nothing Then Return
        Dim tpl = resolver(preset.SkinTemplateId)
        If tpl Is Nothing Then Return

        Dim genderIdx As Integer = If(isFemale, 1, 0)
        Dim head As UInteger = tpl.HeadHdptFormID(genderIdx)
        Dim rear As UInteger = tpl.HeadRearHdptFormID(genderIdx)
        If head = 0UI AndAlso rear = 0UI Then Return

        ' Track each HDPT we inject so Retract can identify and remove ONLY the template's
        ' contribution later. AddHdptIfMissingPreset is idempotent vs the list, but the set
        ' should get the FormID even if it was already present in the list (which may have
        ' come from raw NPC PNAM and now coincides with the template — Retract still needs to
        ' know "the template asserted this one too").
        If head <> 0UI Then
            AddHdptIfMissingPreset(preset.HeadPartFormIDs, head)
            preset.LmTemplateInjectedHdptFormIDs.Add(head)
        End If
        If rear <> 0UI Then
            AddHdptIfMissingPreset(preset.HeadPartFormIDs, rear)
            preset.LmTemplateInjectedHdptFormIDs.Add(rear)
        End If
        ' Only flip Has* if it wasn't already True. If something else (Edit Face / Paste)
        ' set it before us, preserve that authority — we record our own flag separately.
        If Not preset.HasHeadPartFormIDs Then
            ' ⛔⛔ SI ESTA INYECCION ES LA QUE TOMA POSESION, primero se siembra la lista desde la base.
            ' Sin esto el preset queda diciendo "mis head parts son estas DOS" y el resto se rellena con los
            ' defaults de la raza: pelo y ojos cambiados por cargar un preset con «Face parts» destildado.
            If baseParaSembrar IsNot Nothing AndAlso baseParaSembrar.Record IsNot Nothing Then
                Dim delRecord = baseParaSembrar.Record.PartesDeCabeza()
                If delRecord IsNot Nothing Then
                    For Each fid In delRecord
                        AddHdptIfMissingPreset(preset.HeadPartFormIDs, fid)
                    Next
                End If
            End If
            preset.HasHeadPartFormIDs = True
            preset.HasHeadPartFormIDsSetByTemplate = True
        End If
    End Sub

    ''' <summary>Inverse of <see cref="MaterializeLmTemplateBundleToPreset"/>: removes from
    ''' <paramref name="preset.HeadPartFormIDs"/> exactly the HDPTs a previous Materialize call
    ''' injected (tracked in <see cref="LooksmenuLoader.LooksmenuPreset.LmTemplateInjectedHdptFormIDs"/>),
    ''' and resets <c>HasHeadPartFormIDs=False</c> only if Materialize was the one that flipped it
    ''' (tracked via <c>HasHeadPartFormIDsSetByTemplate</c>). Edits made by Edit Face / Paste / Load
    ''' LM HeadParts arrays are preserved verbatim — Retract NEVER touches them.
    '''
    ''' Used by EditBody's LM template combo handler to do a clean revert before applying a new
    ''' template (or when the user goes back to "(none)").</summary>
    Public Sub RetractLmTemplateBundleFromPreset(preset As LooksmenuLoader.LooksmenuPreset)
        If preset Is Nothing Then Return
        If preset.LmTemplateInjectedHdptFormIDs.Count = 0 AndAlso
           Not preset.HasHeadPartFormIDsSetByTemplate Then Return

        For Each fid In preset.LmTemplateInjectedHdptFormIDs
            preset.HeadPartFormIDs.Remove(fid)
        Next
        preset.LmTemplateInjectedHdptFormIDs.Clear()
        If preset.HasHeadPartFormIDsSetByTemplate Then
            preset.HasHeadPartFormIDs = False
            preset.HasHeadPartFormIDsSetByTemplate = False
        End If
    End Sub

    ''' <summary>⛔ RONDA 14 (rev-35, DECISIONES 15b): Paste Look. Del bundle de plantilla de piel LM que el preset
    ''' tiene RASTREADO como inyectado (<see cref="LooksmenuLoader.LooksmenuPreset.LmTemplateInjectedHdptFormIDs"/>), retira
    ''' de <c>HeadPartFormIDs</c> y del rastreo las piezas que NO son la cabeza/headRear de la plantilla para el sexo
    ''' <paramref name="isFemale"/>. Las del sexo pedido quedan donde estan (sin reordenar la lista), asi que pegar entre
    ''' dos NPC del mismo sexo no cambia nada; entre sexos distintos, <see cref="MaterializeLmTemplateBundleToPreset"/>
    ''' pone despues las del destino. No toca las head parts que no estan rastreadas.
    ''' <para>⛔⛔ RONDA 16 (rev-41) + RONDA 17 (rev-46) — PRECONDICION: el rastreo tiene que describir filas de
    ''' <b>esta</b> <c>HeadPartFormIDs</c> puestas por <b>esta</b> <c>SkinTemplateId</c>. Esta funcion BORRA de la lista
    ''' lo que el rastreo le diga, asi que cualquier desalineo del par (lista, plantilla) le saca a alguien una head
    ''' part suya: con un rastreo del ORIGEN sobre una lista del DESTINO («Face parts» destildado) le sacaba al destino
    ''' una head part SUYA que solo coincidia con una del bundle del origen (rev-41), y en el ESPEJO («LM skin template»
    ''' destildado + «Face parts» tildado) le sacaba al ORIGEN una pieza recien pegada que coincidia con el bundle del
    ''' DESTINO resuelto con el sexo del origen (rev-46). La precondicion la garantiza <c>PresetCategoryFilter.BuildFiltered</c>,
    ''' que es la SEDE UNICA del rastreo y lo decide en las cuatro combinaciones de dueños; acá no se repite la
    ''' pregunta.</para></summary>
    Public Sub RetirarInyeccionLmDeOtroSexo(preset As LooksmenuLoader.LooksmenuPreset,
                                            isFemale As Boolean,
                                            resolver As ResolveLmSkinTemplateDelegate)
        If preset Is Nothing OrElse resolver Is Nothing Then Return
        If String.IsNullOrEmpty(preset.SkinTemplateId) OrElse preset.LmTemplateInjectedHdptFormIDs.Count = 0 Then Return
        Dim tpl = resolver(preset.SkinTemplateId)
        If tpl Is Nothing Then Return
        Dim genderIdx As Integer = If(isFemale, 1, 0)
        Dim delSexo As New HashSet(Of UInteger) From {tpl.HeadHdptFormID(genderIdx), tpl.HeadRearHdptFormID(genderIdx)}
        For Each fid In preset.LmTemplateInjectedHdptFormIDs.ToList()
            If delSexo.Contains(fid) Then Continue For
            preset.HeadPartFormIDs.Remove(fid)
            preset.LmTemplateInjectedHdptFormIDs.Remove(fid)
        Next
    End Sub

    Private Sub AddHdptIfMissingPreset(list As List(Of UInteger), hdptFormID As UInteger)
        If hdptFormID = 0UI Then Return
        If list.Contains(hdptFormID) Then Return
        list.Add(hdptFormID)
    End Sub

End Module
