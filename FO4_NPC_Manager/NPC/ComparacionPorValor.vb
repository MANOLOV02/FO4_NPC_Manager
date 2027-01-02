Imports System.Collections
Imports System.Reflection

''' <summary>La igualdad POR VALOR, en un solo lugar, para los dos comparadores que la necesitan: la tabla de
''' canales de <see cref="PresetCategoryFilter"/> y el comparador de estados visuales.
'''
''' <para>⛔ Nace de una regla y de un defecto medido. La regla: escrita dos veces, una de las dos copias
''' termina en <c>Equals</c> — que compara REFERENCIAS y da VERDE con dos listas de contenido distinto. El
''' defecto: un comparador que no puede ver un campo lo daba por igual EN SILENCIO.</para>
'''
''' <para>⛔ El comparador de estados NO lleva lista de campos: <c>NPCVisualState</c> es todo campos públicos y
''' cero propiedades (censado), así que la reflexión los trae todos y un campo que alguien agregue mañana entra
''' solo. Es exactamente lo que <c>CloneVisualState</c> documenta como imposible con una lista a mano —
''' «un campo nuevo que no se agregue acá se pierde SILENCIOSAMENTE en TODO render».</para></summary>
Friend Module ComparacionPorValor

    ''' <summary>Igualdad POR VALOR de dos valores de campo.
    ''' <para>⛔ «Por valor» es POR ESTRUCTURA, no «por su texto». La primera versión comparaba
    ''' <c>Convert.ToString</c> y tenía una guarda que LANZABA cuando un tipo de referencia no traía
    ''' <c>ToString</c> propio — porque ahí el texto degrada al NOMBRE DEL TIPO y dos contenidos distintos
    ''' comparan iguales. La guarda estaba bien puesta; el atajo que custodiaba estaba mal elegido: hacía
    ''' reventar el predicado del COMMIT para cualquier preset de SSE con una head part sin resolver
    ''' (<c>List(Of JslotHeadPart)</c>). Comparar estructuralmente cierra las dos cosas — no afloja nada y
    ''' además elimina la CLASE del problema, que era «el próximo tipo sin ToString vuelve a reventar».</para>
    ''' <para>⛔ Las secuencias se comparan elemento a elemento y RECURSIVAMENTE: en este árbol hay listas de
    ''' listas, y una comparación de un nivel da verde con elementos distintos.</para>
    ''' <para>⛔ Un tipo que define SU PROPIA igualdad (override de <c>Equals</c>) manda: es él quien sabe qué
    ''' significa «igual» para sus datos.</para></summary>
    ''' <summary>⛔ ¿Alguno de los grafos comparados hasta ahora tenia un miembro `Parent`? Lo lee el gate:
    ''' una exclusion que no excluye nada es una excusa muerta, y una excusa muerta tapa el proximo defecto.
    ''' Se publica como CONTADOR y no como booleano para que el caso pueda decir cuantos vio.</summary>
    Friend Function ControlarPunterosAlPadre() As Boolean
        Return vioPadre
    End Function

    Private vioPadre As Boolean = False

    Friend Function IgualPorValor(a As Object, b As Object) As Boolean
        Return IgualPorValor(a, b, 0, "", New List(Of Tuple(Of Object, Object))())
    End Function

    ''' <summary>Tope de anidamiento. ⛔ Cuando se pasa se LANZA, no se corta: truncar daría «iguales» sobre
    ''' dos grafos que nadie termino de mirar, que es justo el verde en vacío que este módulo evita. El valor
    ''' es holgado para los datos de este árbol (preset → lista → struct → array).</summary>
    Private Const PROFUNDIDAD_MAXIMA As Integer = 16

    ''' <param name="ruta">⛔⛔ EL CAMINO recorrido hasta aca, para que el tope de anidamiento se
    ''' pueda JUZGAR. Con solo el tipo del fondo -- «paso los 16 niveles comparando System.String[]»-- no se
    ''' distingue un ciclo (donde el tope es correcto y hay que cortar la rama) de un dato genuinamente
    ''' profundo (donde el tope esta corto). Son cosas opuestas y el arreglo de una empeora la otra.</param>
    ''' <param name="camino">⛔⛔ LOS PARES YA ABIERTOS, para reconocer un CICLO.
    ''' <para>El esquema de records es un grafo ciclico -- `Def.Members` vuelve a su `DefParent`-- y las
    ''' vistas canonicas lo exponen como propiedad publica. Comparando `ObjectTemplateCombinations` el
    ''' recorrido daba vueltas por `Members[0].DefParent.Members[0].DefParent...` hasta chocar el tope, y
    ''' eso hacia REVENTAR a 1134 de 4365 NPC de Fallout.</para>
    ''' <para>⛔ Se corta por IDENTIDAD DEL PAR, no subiendo el tope: si este mismo par (a, b) ya esta
    ''' abierto mas arriba, seguir no agrega informacion -- la respuesta la decide la llamada de afuera.
    ''' Subir el tope solo habria movido el choque unos niveles mas alla; y una lista de tipos a evitar
    ''' seria una segunda ley que mantener. El tope queda igual, de red por si aparece otra forma.</para></param>
    Private Function IgualPorValor(a As Object, b As Object, nivel As Integer, ruta As String,
                                   camino As List(Of Tuple(Of Object, Object))) As Boolean
        If a Is Nothing AndAlso b Is Nothing Then Return True
        If a Is Nothing OrElse b Is Nothing Then Return False
        ' ⛔⛔ LA MISMA INSTANCIA ES IGUAL A SI MISMA, y cortar aca no es un atajo: es cierto para
        ' cualquier grafo. Lo que resuelve es concreto -- las vistas canonicas exponen el ESQUEMA del record
        ' como propiedad publica, y el esquema es metadato COMPARTIDO: los dos lados apuntan al MISMO objeto.
        ' Sin este corte, comparar `ObjectTemplateCombinations` se iba a recorrer el esquema entero
        ' (`.Node.Def.DefParent.Members[12].Element.Members[2]...EnumValues[0].Key`) y reventaba en 1134 de
        ' 4365 NPC de Fallout. No se compara el esquema porque no es dato del NPC: es la definicion del
        ' formato, identica por construccion.
        If Not a.GetType().IsValueType AndAlso ReferenceEquals(a, b) Then Return True
        If nivel > PROFUNDIDAD_MAXIMA Then
            Throw New InvalidOperationException(
                "IgualPorValor went past " & PROFUNDIDAD_MAXIMA & " levels comparing " & a.GetType().FullName &
                ". PATH: " & ruta &
                " | either there is a cycle, or the data is deeper than expected. It THROWS instead of truncating, " &
                "because truncating would say EQUAL about two graphs nobody finished looking at.")
        End If

        Dim ta = a.GetType(), tb = b.GetType()
        If ta IsNot tb Then Return False

        ' ⛔ El ciclo se reconoce ANTES de bajar otro nivel. Solo para tipos de referencia: dos enteros
        ' iguales no son "el mismo nodo".
        If Not ta.IsValueType Then
            For Each par In camino
                If ReferenceEquals(par.Item1, a) AndAlso ReferenceEquals(par.Item2, b) Then Return True
            Next
            camino.Add(Tuple.Create(a, b))
        End If
        Try

        ' Escalares y todo lo que ya sabe compararse solo.
        If ta.IsPrimitive OrElse ta.IsEnum OrElse TypeOf a Is String OrElse TypeOf a Is Decimal OrElse
           TypeOf a Is DateTime OrElse TypeOf a Is TimeSpan OrElse TypeOf a Is Guid OrElse
           TypeOf a Is Drawing.Color Then
            Return Object.Equals(a, b)
        End If

        Dim ea = TryCast(a, IEnumerable)
        Dim eb = TryCast(b, IEnumerable)
        If ea IsNot Nothing AndAlso eb IsNot Nothing Then
            Dim la = ea.Cast(Of Object)().ToList()
            Dim lb = eb.Cast(Of Object)().ToList()
            If la.Count <> lb.Count Then Return False
            For i = 0 To la.Count - 1
                If Not IgualPorValor(la(i), lb(i), nivel + 1, ruta & "[" & i & "]", camino) Then Return False
            Next
            Return True
        End If

        ' ⛔ El tipo que DEFINE su propia igualdad manda: es él quien sabe qué significa «igual» para sus
        ' datos. Se detecta por el `DeclaringType` del override, no por si `Equals` existe — existe siempre.
        Dim eq = ta.GetMethod("Equals", New Type() {GetType(Object)})
        If eq IsNot Nothing AndAlso eq.DeclaringType IsNot GetType(Object) AndAlso
           eq.DeclaringType IsNot GetType(ValueType) Then
            Return Object.Equals(a, b)
        End If

        ' Estructural: todos los campos públicos y las propiedades legibles SIN índice. Las indexadas se
        ' saltean a propósito — no se puede enumerar su dominio, y `Item(i)` de una lista ya viaja por la
        ' rama de secuencia de arriba.
        Dim miro As Boolean = False
        For Each f In ta.GetFields(BindingFlags.Public Or BindingFlags.Instance)
            miro = True
            If Not IgualPorValor(f.GetValue(a), f.GetValue(b), nivel + 1, ruta & "." & f.Name, camino) Then Return False
        Next
        For Each pr In ta.GetProperties(BindingFlags.Public Or BindingFlags.Instance)
            If Not pr.CanRead OrElse pr.GetIndexParameters().Length > 0 Then Continue For
            ' ⛔⛔ UN PUNTERO HACIA ARRIBA NO ES PARTE DEL VALOR. Un miembro que apunta al
            ' CONTENEDOR describe donde vive el objeto, no que contiene: seguirlo convierte "comparar este
            ' nodo" en "comparar el documento entero". Medido: comparando `ObjectTemplateCombinations`
            ' entre el render y el horneado, el recorrido subia
            ' `.Node.Parent.Parent.Parent.Parent.Parent.Parent.Parent` hasta la raiz del plugin y volvia a
            ' bajar por `Children`, y reventaba en 1020 de 4365 NPC de Fallout.
            ' ⛔ No aparecia antes porque los dos casos que existian comparaban grafos que COMPARTEN
            ' las instancias --el clon, y el A/B contra si mismo-- y el atajo por identidad cortaba en el
            ' primer nodo. Con DOS PARSEOS distintos la identidad no cierra y el puntero se recorre.
            ' ⛔ Es una regla por FORMA, no una lista de tipos: cualquier tipo con `Parent` la hereda.
            ' Y tiene control: `ControlarPunterosAlPadre` avisa si nada de lo que se compara tiene uno.
            If String.Equals(pr.Name, "Parent", StringComparison.Ordinal) Then
                vioPadre = True
                Continue For
            End If
            miro = True
            If Not IgualPorValor(pr.GetValue(a, Nothing), pr.GetValue(b, Nothing), nivel + 1, ruta & "." & pr.Name, camino) Then Return False
        Next
        If Not miro Then
            ' ⛔ Un tipo de referencia sin UN SOLO miembro público legible y sin `Equals` propio no se puede
            ' comparar por valor, y darlo por igual sería la misma ceguera de antes con otro disfraz.
            Throw New InvalidOperationException(
                "IgualPorValor cannot compare " & ta.FullName & ": it has no Equals of its own nor a single " &
                "readable public member. Calling it equal would be comparing two objects nobody looked at.")
        End If
        Return True
        Finally
            If Not ta.IsValueType AndAlso camino.Count > 0 Then camino.RemoveAt(camino.Count - 1)
        End Try
    End Function

    ''' <summary>El NOMBRE del primer campo que difiere, o Nothing si son iguales. Es la forma que usa un gate:
    ''' un booleano pelado obliga a re-recorrer a mano para poder decir QUÉ se rompió, y esa segunda pasada
    ''' escrita aparte es una segunda ley.</summary>
    ''' <summary>⛔⛔ CAMPOS QUE SON LA ENTRADA, NO UN VALOR DEL ESTADO. `RecordBase` es el record
    ''' con el que se dibuja: un GRAFO entero, no un dato comparable. Compararlo por valor recorre el record
    ''' completo y revienta a los 16 niveles de profundidad -- y eso ya paso: el caso que controla las
    ''' excepciones del comparador reventaba en 6452 de 6452 sujetos y, como su `Catch` era mudo, imprimia
    ''' "difiere en 0 NPC = EXCEPCION MUERTA" sobre CERO mediciones.
    ''' <para>⛔ Vive ACA y no en cada gate: una lista de exclusiones copiada es una lista que diverge, que
    ''' es justo lo que dice el comentario de las excepciones de mas abajo.</para>
    ''' <para>⛔ Y tiene CONTROL: si el campo desaparece del estado, `ControlarEntradas` avisa. Una
    ''' exclusion sin control es el escondite del proximo defecto.</para></summary>
    ''' <summary>⛔⛔ `BaseArmadaDesde` y `BaseArmadaDesdeTerminal` entran por la MISMA razon que
    ''' `RecordBase`, no por una distinta: son su FECHA y VIAJAN CON ELLA (`NpcStateResolver.vb:532`, "son la
    ''' base y su FECHA"), son `NPC_Data` --el mismo grafo entero-- y sus consumidores las preguntan por
    ''' REFERENCIA, no por valor: `MainForm.vb:10875` y `:10951` usan `Object.ReferenceEquals`. Con
    ''' `entradasPorIdentidad:=True` --el CLON-- eso es justo lo que se compara, asi que ese caso deja de pasar
    ''' POR ACCIDENTE (hoy sobrevive solo porque `IgualPorValor` corta por `ReferenceEquals` en `:71`) y pasa a
    ''' afirmar la ley de verdad.
    ''' <para>⛔⛔ Y NO SALEN DE <see cref="DebenDiferirEntreRenderYBake"/>: estar aca las saca del
    ''' comparador de las dos sedes, que es una EXCLUSION, y una exclusion sin testigo vivo es el escondite del
    ''' proximo defecto. El testigo vivo --con cuenta-- es la otra lista, y por eso los dos nombres estan en LAS
    ''' DOS. `ControlarEntradas` de aca abajo solo verifica que el NOMBRE siga existiendo: NO es control de
    ''' exclusion muerta y no hay que confundirlo con uno.</para></summary>
    Friend ReadOnly ENTRADAS_NO_VALORES As String() = {"RecordBase", "BaseArmadaDesde", "BaseArmadaDesdeTerminal"}

#If DEBUG Then
    ''' <summary>Devuelve el nombre de la entrada declarada que el estado YA NO TIENE, o Nothing. Lo llama el
    ''' gate: sin esto, el dia que `RecordBase` se renombre la exclusion queda tapando un campo que no existe
    ''' y el comparador vuelve a comparar el grafo entero sin que nadie se entere.</summary>
    Friend Function ControlarEntradas() As String
        Dim todos = GetType(MainForm.NPCVisualState).GetFields(BindingFlags.Public Or BindingFlags.Instance).
                    Select(Function(f) f.Name).ToList()
        For Each nombre As String In ENTRADAS_NO_VALORES
            If Not todos.Contains(nombre) Then Return nombre
        Next
        Return Nothing
    End Function
#End If

    ''' <param name="entradasPorIdentidad">True --lo normal-- compara las ENTRADAS con `ReferenceEquals`:
    ''' es la pregunta del CLON, "¿es la misma instancia?". False las SALTEA, y hace falta cuando los dos
    ''' estados los construyeron sedes DISTINTAS: cada una arma su base por su lado y no van a compartir
    ''' instancia nunca, asi que la respuesta estaria escrita antes de mirar.
    ''' <para>⛔ Esto lo aprendi rompiendolo: el caso que compara render contra horneado salio rojo con
    ''' 6452 de 6452 y 4365 de 4365 en su primera corrida --todos-- y encima, como esta funcion devuelve el
    ''' PRIMER campo distinto, `RecordBase` TAPABA todo lo demas: gritaba sin medir.</para>
    ''' <para>⛔ Con False no se prueba nada sobre la base EN SI; se prueban los campos de VALOR que la
    ''' base produce. Una base distinta en un campo que se consume aparece; en algo que ningun campo del
    ''' estado lee, no.</para></param>
    Friend Function PrimerCampoDistinto(a As MainForm.NPCVisualState,
                                        b As MainForm.NPCVisualState,
                                        excepto As IEnumerable(Of String),
                                        Optional entradasPorIdentidad As Boolean = True) As String
        If a Is Nothing OrElse b Is Nothing Then
            Return If(a Is b, Nothing, "(one of the two states is Nothing)")
        End If
        Dim saltear As New HashSet(Of String)(If(excepto, Enumerable.Empty(Of String)()), StringComparer.Ordinal)
        ' ⛔⛔ LAS ENTRADAS SE COMPARAN POR IDENTIDAD, NO SE SALTEAN. Saltearlas dejo CIEGO al caso
        ' del clon justo en el unico campo cuya perdida tiene sintoma escrito: con la base en Nothing, los
        ' tres compositores del horneado devuelven Nothing. Y no son un valor: son la MISMA instancia o no
        ' lo son, asi que `ReferenceEquals` es la pregunta correcta y ademas no recorre el grafo.
        For Each nombre As String In ENTRADAS_NO_VALORES
            saltear.Add(nombre)
            If Not entradasPorIdentidad Then Continue For
            Dim fe = GetType(MainForm.NPCVisualState).GetField(nombre)
            If fe Is Nothing Then Continue For
            If Not ReferenceEquals(fe.GetValue(a), fe.GetValue(b)) Then Return nombre
        Next
        For Each f In GetType(MainForm.NPCVisualState).GetFields(BindingFlags.Public Or BindingFlags.Instance)
            If saltear.Contains(f.Name) Then Continue For
            Try
                If Not IgualPorValor(f.GetValue(a), f.GetValue(b)) Then Return f.Name
            Catch ex As InvalidOperationException
                ' ⛔⛔ EL LIMITE DE PROFUNDIDAD TIENE QUE DECIR EN QUE CAMPO SALTO. Sin el nombre, el
                ' llamador ve "el comparador reventó" y no puede juzgar si el limite esta corto o si hay un
                ' ciclo de verdad -- que son cosas opuestas. Se re-lanza con el campo adelante.
                Throw New InvalidOperationException($"field `{f.Name}`: {ex.Message}", ex)
            End Try
        Next
        Return Nothing
    End Function

    ''' <summary>Los campos que DEBEN diferir entre la sede del render y la del bake, y por qué (una sola lista para los dos juegos y su poblacion por campo desde el 9-dic, §3q rev6-24: el bloque de comentarios de abajo, <see cref="DebenDiferirEntreRenderYBake"/> y <see cref="EnLaPoblacionDeLaExcepcion"/>). Vive acá
    ''' y no en cada gate porque una lista de excepciones copiada es una lista que diverge.
    ''' <list type="bullet">
    ''' <item><c>ModelSourceFormID</c> — el bake se lo asigna DESPUÉS de proyectar; el render lo deja en 0.</item>
    ''' <item><c>DefaultOutfitFormID</c> / <c>SleepOutfitFormID</c> / <c>InventorySourceFormID</c> — el render
    ''' sale de la cadena de Inventory, el bake de <c>CreateOwnInventoryState</c> (el record propio).</item>
    ''' <item><c>BaseArmadaDesde</c> / <c>BaseArmadaDesdeTerminal</c> — la FECHA de la base; el detalle está
    ''' en el bloque de comentarios de abajo, que es donde vive la ley completa.</item>
    ''' </list>
    ''' <para>⛔⛔ LAS CUENTAS, Y POR QUÉ ESTE PÁRRAFO SE REESCRIBE ENTERO CADA VEZ. Acá decía <b>TRES</b>
    ''' arriba con SEIS en la lista, y publicaba seis cifras de las que <b>cinco quedaron refutadas</b> por la
    ''' corrida del 21-sep (decía fo4 <c>ModelSourceFormID</c> 3231 / <c>DefaultOutfit</c> 84 /
    ''' <c>SleepOutfit</c> 10 y sse <c>DefaultOutfit</c> 919 / <c>SleepOutfit</c> 176). Es EL MISMO defecto que
    ''' este bloque narraba dos párrafos más abajo — «el mismo resumen decia CINCO arriba, CUATRO abajo y el
    ''' arreglo tenia TRES» — repetido con otro número. Una cuenta sin fecha envejece y después miente.
    ''' <b>MEDIDO el 21-sep</b> (SUPERADO: las cuentas vigentes, del 9-dic y por juego, estan en el bloque de abajo) con <c>--g16</c> (sujetos: 4365 fo4 / 6452 sse), difiere en (fo4/sse):
    ''' <c>ModelSourceFormID</c> 4365/6452 · <c>BaseArmadaDesde</c> 4365/6452 ·
    ''' <c>InventorySourceFormID</c> 2567/3147 · <c>BaseArmadaDesdeTerminal</c> 2126/2457 ·
    ''' <c>DefaultOutfitFormID</c> 64/853 · <c>SleepOutfitFormID</c> 1/175.</para>
    ''' <para>⛔ <c>VariantLabel</c> estuvo acá y SALIÓ: está declarado y NUNCA ASIGNADO — por ninguna de las
    ''' dos sedes — así que no es que «deba diferir», es que vale lo mismo siempre. Lo cazó el control de
    ''' excepciones muertas del gate, y sacarlo es lo correcto: una excepción que no tapa nada hoy tapa algo
    ''' mañana. <c>InventorySourceFormID</c> salió POR LO MISMO y <b>volvió</b>: desde que se asigna diverge de
    ''' verdad, y hoy son 2567/3147. Los dos párrafos que decían «SALIERON» y «VOLVIO» por separado se
    ''' contradecían; queda este.</para>
    ''' <para>⛔ `TraitsSourceFormID` ESTABA acá —con cuenta 2457/1429— y SALIÓ: que difiriera no era una ley
    ''' sino EL DEFECTO, un campo con dos significados según el camino. El horneado ahora lleva el mismo
    ''' terminal que el render, y el gate la caza en vez de exigirla.</para></summary>
    ' ⛔⛔ `BaseArmadaDesde` y `BaseArmadaDesdeTerminal`: la FECHA de la base. La ley NO es "el bake no
    ' fecha" sino EL QUE NO PUBLICA NO FECHA -- y hoy tiene TRES productores, no dos:
    '     `NpcStateFactory.vb:236`      el horneado, `baseArmadaDesde:=Nothing` explicito (`:227` dice por que)
    '     `NpcSkinLivePreview.vb:87-89` la vista previa de piel, los dos en `Nothing`, con el mismo argumento
    '     `NpcStateResolver.vb:193-194` el render, que SI publica en `LastRenderedState` y por eso SI fecha
    ' Un estado sin fecha lo lee `MainForm.RecordEfectivoParaAutoria` como VENCIDO y recalcula; uno con fecha
    ' inventada diria "fresca" sobre una instancia que no es la de la sesion. Por eso divergir es LA LEY.
    ' ⛔⛔ VAN ACA ADEMAS DE EN `ENTRADAS_NO_VALORES`, y el nombre repetido es A PROPOSITO. LO QUE HACE
    ' CADA UNO, porque es lo primero que se malinterpreta: para estos dos campos, la entrada de ESTA lista
    ' **NO ES LA QUE SALTEA**. `PrimerCampoDistinto` recorre `ENTRADAS_NO_VALORES` PRIMERO (`:209-215`) y ahi
    ' ya quedan en `saltear`, dos bucles antes de mirar el `excepto`. El unico papel de estos dos nombres ACA
    ' es ser el TESTIGO VIVO de G16-c. Si alguien lee "esta en las dos listas" como redundancia y borra una,
    ' va a borrar justo esta -- y con ella lo unico que avisa si manana alguien "arregla" el horneado
    ' sellandole una fecha. G16-c los cuenta
    ' con `IgualPorValor` directo (`Program.vb:2131-2137`), que con un lado en `Nothing` corta en `:62-63` y no
    ' toca el `NPC_Data`; si dejan de diferir sale `EXCEPCION MUERTA` y el gate se pone ROJO.
    ' MEDIDO el 21-sep (`--g16`, sujetos 4365 fo4 / 6452 sse):
    '     `BaseArmadaDesde`          difiere en 4365/4365 (fo4) y 6452/6452 (sse) -- TODOS.
    '     `BaseArmadaDesdeTerminal`  difiere en 2126/4365 (fo4) y 2457/6452 (sse) -- SOLO LOS HEREDEROS: el
    '        render lo sella unicamente si `traits.SourceFormID <> 0 AndAlso <> npc.FormID`
    '        (`NpcStateResolver.vb:172-175`), asi que para un no-heredero las dos sedes dicen `Nothing` y
    '        COINCIDEN, legitimamente.
    '        ⛔ ESTA CIFRA NO ES UNA TASA. `2126 de 4365` no se lee "difiere en el 48 %" ni "falla en la
    '        mitad": se lee "difiere en LOS HEREDEROS, que son 2126". El denominador son todos los NPC y el
    '        numerador es la POBLACION A LA QUE LA LEY APLICA. Leerla como tasa de defecto manda a alguien a
    '        perseguir 2239 sujetos que estan bien.
    '     `Avisos` (pre-S7 paso 6) -- los avisos de UNA resolucion de la vista (un ancla que ya no puede salir y se re-sorteo, P6-2 /
    '        rv-87): el horneado no re-sortea nada (toma las elecciones de la vista, rv-82), asi que no los tiene. Las ELECCIONES
    '        (`ObjectTemplateEleccion`, `EleccionesDeRopa`, `ContextoLlkcDeRopa`, `NivelDeLista`, `Legendaria`) NO estan aca: tienen que
    '        ser iguales en el render y en el horneado.
    ' ⛔⛔ LA LISTA ES POR JUEGO desde pre-S7 paso 6d (9-dic). Con 6d el render del gate se ancla a TODAS las ranuras del horneado
    ' (`LeveledLeafPin.DelEstado`, rv6-09), y dos excepciones quedaron MUERTAS en un juego y vivas en el otro. Por la regla de este
    ' archivo (la excepcion muerta SALE y G16-d pasa a exigir la igualdad: `VariantLabel`, `TraitsSourceFormID`), cada una sale SOLO del
    ' juego donde murio. MEDIDO el 9-dic NPC por NPC (`EstadoAbGate --g16` y el volcado por reflexion de p5i contra 6d,
    ' C:\RE-Tooling\docs\pre_s7_s7\out\paso6d\dir\p6d4_g16_dif_fo4.txt / _sse.txt; sujetos 4365 fo4 / 6452 sse), difiere en (fo4/sse):
    '     `ModelSourceFormID` 4365/6452 · `BaseArmadaDesde` 4365/6452 · `InventorySourceFormID` 2567/3147 ·
    '     `BaseArmadaDesdeTerminal` 2126/2457 · `DefaultOutfitFormID` 53/848 · `SleepOutfitFormID` 0/175 · `Avisos` 1/0.
    '     `SleepOutfitFormID` SALE de FO4: el unico que difería (p5i, 1: `DLC03POI04_LvlFeralGhoulGlowingOne` `DLCCoast.esm:04D213`)
    '        venia de la hoja de Inventory que el gate no anclaba (p5i sorteaba esa ranura con semilla = FormID); anclada la ranura 8 del
    '        horneado, el render da el atuendo del registro. En SSE sigue viva (175).
    '     `Avisos` SALE de SSE: el unico aviso del render contra el horneado que aparece en el orden de carga instalado es «la lista no
    '        da actor con List level 1»
    '        (FO4: `DLC03MQ02_LvlMirelurkHunter` `DLCCoast.esm:048C08`, el objeto por defecto DFOB, 0x140309F2E); en SSE ningun NPC del
    '        orden de carga tiene una lista sin actor posible con nivel 1 (propuesta pre-S7 §2.10.4, «en SSE, 0»). En FO4 sigue viva (1).
    '     ⛔ LAS DOS SALIDAS SON DEL ORDEN DE CARGA INSTALADO: con otros plugins G16-d puede ponerse rojo en `SleepOutfitFormID` (FO4)
    '        o en `Avisos` (SSE); entonces se mide el sujeto y se decide, no se vuelve a meter el campo a ciegas.
    ' ⛔⛔ §3q (9-dic, rev6-24 del revisor, implementacion_paso6_r1.md): LA LISTA POR JUEGO DE ARRIBA SE RETIRA. Que una excepcion de 0 en
    ' un juego es una propiedad del ORDEN DE CARGA INSTALADO, no una ley: un conteo del corpus no se convierte en ley del gate. Las dos
    ' excepciones (`SleepOutfitFormID`, `Avisos`) quedan en LOS DOS juegos, y el testigo de cada excepcion es su POBLACION
    ' (<see cref="EnLaPoblacionDeLaExcepcion"/>): sus diferencias tienen que caer DENTRO de ella, y la excepcion esta «muerta» solo si su
    ' poblacion no esta vacia y difiere en 0. Las cuentas del 9-dic de arriba siguen valiendo como medicion.
    ' ⛔⛔ §3s (10-dic, rev6-32 del revisor, «Verificacion de las correcciones»): la CONTENCION de rev6-24 se reemplaza por la IGUALDAD: el
    ' conjunto de NPC donde difiere tiene que SER su poblacion (EnLaPoblacionDeLaExcepcion; la del atuendo afinada: terminal de Inventory
    ' que no es el propio Y el campo del registro del terminal distinto del propio). Poblacion vacia = el campo tiene que ser igual en
    ' todos, como si no estuviera exceptuado; ya no hay «excepcion muerta».
    '     `HojasPorLista` (§3r, rev6-26 del revisor) -- el MAPA de la resolucion de la vista (lista -> hoja que el render uso: las listas que
    '        sortearon las ranuras y las que se pidieron mas adentro, FO4 0x140309E4E), que la app lee para saber que hoja de una lista esta en
    '        pantalla (MainForm.ResolveLvlnPick_Friend). El horneado no camina con el sorteo de la vista ni la lee: su estado no tiene mapa
    '        (vacio). Poblacion: los estados del render con el mapa no vacio (los que caminaron una lista).
    Private ReadOnly DebenDiferir As String() = {
        "ModelSourceFormID", "DefaultOutfitFormID", "SleepOutfitFormID", "InventorySourceFormID", "BaseArmadaDesde", "BaseArmadaDesdeTerminal",
        "Avisos", "HojasPorLista"
    }

    ''' <summary>Los campos que DEBEN diferir entre la sede del render y la del bake, en los dos juegos (el bloque de arriba dice por que y
    ''' con que cuentas). Una sola sede para G16-c (las cuenta) y G16-d (las saltea).</summary>
    Friend Function DebenDiferirEntreRenderYBake() As String()
        Return DebenDiferir.ToArray()
    End Function

    ''' <summary>§3s (rev6-32 of the reviewer, implementacion_paso6_r1.md «Verificacion de las correcciones», 10-dic; replaces the
    ''' containment of rev6-24): THE POPULATION of an exception - the subjects in which the two seats DO differ in that field, by why they
    ''' differ (the block above). G16-c judges EQUALITY: the set of subjects that differ has to BE the population (no difference outside it,
    ''' no subject of it without the difference). An empty population is no longer «not judged»: the field then has to be equal in every
    ''' subject, as if it were not excepted; there is no «dead exception» any more.
    ''' <list type="bullet">
    ''' <item>the outfit (<c>DefaultOutfitFormID</c>, <c>SleepOutfitFormID</c>): the render takes it from the record of the Inventory terminal,
    ''' the bake from the own record (both through <see cref="NpcStateFactory.CreateOwnInventoryState"/>), so they differ exactly where the
    ''' render's Inventory terminal (<c>InventorySourceFormID</c>) is not the NPC AND that field of the terminal's record is not the own
    ''' record's;</item>
    ''' <item><c>InventorySourceFormID</c>: the render's Inventory terminal is not the NPC (the bake's is the NPC);</item>
    ''' <item><c>BaseArmadaDesdeTerminal</c>: the heirs - the render seals it only when the Traits terminal is not 0 and not the NPC
    ''' (<c>NpcStateResolver.ResolveNPCBaseState</c>, «If traits.SourceFormID &lt;&gt; 0UI AndAlso traits.SourceFormID &lt;&gt; npc.FormID»,
    ''' NpcStateResolver.vb:379); the bake never seals it (NpcStateFactory.EstadoDelHorneado, baseArmadaDesdeTerminal:=Nothing);</item>
    ''' <item><c>Avisos</c>: the bake has none (it re-rolls nothing, rv-82): the render's state carries notices;</item>
    ''' <item><c>HojasPorLista</c> (§3r, rev6-26): the bake has no map: the render's map is not empty;</item>
    ''' <item><c>ModelSourceFormID</c> (the bake sets it, the render leaves 0) and <c>BaseArmadaDesde</c> (only the render dates the base):
    ''' every subject.</item></list>
    ''' A field of <see cref="DebenDiferir"/> without a population here throws: a new exception has to declare its population.</summary>
    ''' <param name="npc">the NPC (its own record).</param>
    ''' <param name="registroDe">FormID -> NPC (the session's reader), for the record of the render's Inventory terminal.</param>
    Friend Function EnLaPoblacionDeLaExcepcion(campo As String, render As MainForm.NPCVisualState, npc As NPC_Data,
                                               registroDe As Func(Of UInteger, NPC_Data)) As Boolean
        If render Is Nothing Then Throw New ArgumentNullException(NameOf(render))
        If npc Is Nothing Then Throw New ArgumentNullException(NameOf(npc))
        Select Case campo
            Case "DefaultOutfitFormID", "SleepOutfitFormID"
                If render.InventorySourceFormID = npc.FormID Then Return False
                Dim terminal = registroDe(render.InventorySourceFormID)
                If terminal Is Nothing OrElse terminal.Record Is Nothing Then
                    Throw New InvalidOperationException($"the render's Inventory terminal {render.InventorySourceFormID:X8} has no readable record")
                End If
                Dim delTerminal = NpcStateFactory.CreateOwnInventoryState(terminal)
                Dim propio = NpcStateFactory.CreateOwnInventoryState(npc)
                If campo = "DefaultOutfitFormID" Then Return delTerminal.DefaultOutfitFormID <> propio.DefaultOutfitFormID
                Return delTerminal.SleepOutfitFormID <> propio.SleepOutfitFormID
            Case "InventorySourceFormID" : Return render.InventorySourceFormID <> npc.FormID
            Case "BaseArmadaDesdeTerminal" : Return render.TraitsSourceFormID <> 0UI AndAlso render.TraitsSourceFormID <> npc.FormID
            Case "Avisos" : Return render.Avisos IsNot Nothing AndAlso render.Avisos.Count > 0
            Case "HojasPorLista" : Return render.HojasPorLista IsNot Nothing AndAlso render.HojasPorLista.Count > 0
            Case "ModelSourceFormID", "BaseArmadaDesde" : Return True
            Case Else : Throw New ArgumentException($"the exception `{campo}` declares no population", NameOf(campo))
        End Select
    End Function

End Module
