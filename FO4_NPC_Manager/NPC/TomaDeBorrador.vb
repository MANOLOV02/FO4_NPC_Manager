''' <summary>EL PROTOCOLO de un editor de borrador sobre el REGISTRO: se TOMA un FormID —y en ese mismo
''' gesto se captura todo lo que hace falta para poder deshacer y para decidir si quedó sucio— y después
''' se ABANDONA o se acepta.
'''
''' <para>⛔ <b>Es UNA clase y no tres copias adentro de tres formularios.</b> Las leyes que aplica
''' —cuándo dar de baja un registro, contra qué se compara la suciedad— vivían escritas a mano en
''' <c>ArmoEditor_Form</c>, <c>ArmaEditor_Form</c> y <c>MswpSubEditor_Form</c>. Un <c>Form</c> no se
''' instancia desde una consola, así que ninguna de las tres se podía MEDIR: es exactamente la forma en
''' que un gate pasa en vacío. Acá adentro no hay UI, y por eso el testigo las recorre.</para>
'''
''' <para>⛔ <b>Los cinco delegados TIRAN si vienen Nothing.</b> Cada uno apaga en silencio una mitad de
''' la ley, y el modo de falla es siempre el mismo: el editor sigue andando normal y el trabajo del
''' usuario se pierde sin un aviso. Es la misma regla que ya fija
''' <see cref="Borradores.ReidentificarComoClon"/>: un delegado nulo es error de LLAMADOR, no un dato
''' posible.</para>
'''
''' <para>⛔ <b>GENÉRICA, y por eso hay UNA ley y no tres.</b> Mismo motivo que
''' <see cref="FotosDeBorrador(Of TVista)"/>: los borradores NO comparten interfaz —no hay tipo común del
''' que colgar <c>.FormID</c> o <c>.Record</c>—, así que lo que cambia entre clases entra por delegado y
''' la ley queda escrita una sola vez.</para></summary>
Friend NotInheritable Class TomaDeBorrador(Of TD As Class)

    Private ReadOnly _buscar As Func(Of UInteger, TD)
    Private ReadOnly _registrar As Action(Of TD)
    Private ReadOnly _bajar As Action(Of UInteger)
    Private ReadOnly _idDe As Func(Of TD, UInteger)
    Private ReadOnly _construirBase As Func(Of UInteger, TD)

    Private _actual As TD
    Private _snapshot As TD
    Private _registroPrevio As TD
    Private _base As TD

    ''' <summary>La LÍNEA DE BASE PRISTINA del FormID tomado: el record tal como está en el archivo,
    ''' construido por la MISMA fábrica que arma el borrador override.
    ''' <para>Nothing cuando no hay record que leer (un borrador nuevo, cuyo FormID es provisional) o
    ''' cuando construirla falló ⇒ el volcado marca SUCIO, que es la dirección segura.</para></summary>
    Friend ReadOnly Property Base As TD
        Get
            Return _base
        End Get
    End Property

    Friend Sub New(buscar As Func(Of UInteger, TD), registrar As Action(Of TD),
                   bajar As Action(Of UInteger), idDe As Func(Of TD, UInteger),
                   construirBase As Func(Of UInteger, TD))
        If buscar Is Nothing Then Throw New ArgumentNullException(NameOf(buscar),
            "Without a finder there is no reversal: whether the record under the FormID is your own or someone else's cannot be known.")
        If registrar Is Nothing Then Throw New ArgumentNullException(NameOf(registrar),
            "Without a registrar there is no reversal: what was registered cannot be put back.")
        If bajar Is Nothing Then Throw New ArgumentNullException(NameOf(bajar),
            "Without a removal, an abandoned draft stays registered forever and the save emits it.")
        If idDe Is Nothing Then Throw New ArgumentNullException(NameOf(idDe),
            "Without the draft's FormID there is nothing to look for or to remove.")
        If construirBase Is Nothing Then Throw New ArgumentNullException(NameOf(construirBase),
            "Without a baseline, dirtiness would be decided against the opening state — which is the defect this closes.")
        _buscar = buscar
        _registrar = registrar
        _bajar = bajar
        _idDe = idDe
        _construirBase = construirBase
    End Sub

    ''' <summary>Tomar el FormID del borrador que se va a editar. Corre EN EL MISMO GESTO que el snapshot
    ''' de apertura y ANTES del primer volcado.
    ''' <para>⛔ El orden es la mitad de la ley: el primer volcado REGISTRA el borrador nuevo, así que
    ''' capturar después haría que el editor se encontrara a SÍ MISMO como «registro previo» y no diera
    ''' de baja nunca — un borrador cancelado quedaría vivo y el guardado lo emitiría.</para>
    ''' <para>La base va bajo <c>Try</c> por lo mismo que el snapshot: construirla parsea y copia un record
    ''' del disco, eso puede tirar, esto corre desde manejadores sin <c>Try</c> y la app usa
    ''' <c>UnhandledExceptionMode.ThrowException</c> — un throw acá CIERRA la app. Sin base se marca sucio,
    ''' que es la dirección segura.</para></summary>
    ''' <para>⛔⛔ Y MARCA EL FormID COMO TOMADO, que es lo que faltaba. La recursión del editor de
    ''' head parts —el extra de un head part ES un head part— permite que DOS editores tengan el
    ''' MISMO borrador: los dos apuntan al mismo objeto, porque el borrador ES el record y se comparte
    ''' por referencia. Consecuencia medida por lectura: el Cancel del anidado es un no-op mudo (el
    ''' padre re-registra el objeto mutado con la próxima tecla) y su OK se pierde (el `CommitVivo`
    ''' del padre vuelca su formulario viejo encima). La marca vive ACÁ y no en el formulario porque
    ''' la toma es quién sabe qué está tomado — en el formulario habría que repetirla en los OCHO
    ''' editores y ningún testigo la alcanzaría.</para></summary>
    ''' <para>⛔⛔ DEVUELVE False SI ESE BORRADOR YA ESTÁ TOMADO POR OTRA TOMA, y ésa es LA SEDE de
    ''' la ley «un borrador no se abre dos veces». Antes la pregunta vivía en dos call sites del
    ''' editor de head parts y acá se marcaba igual, en silencio: la ley dependía de que cada editor
    ''' nuevo se acordara de preguntar, y las otras nueve puertas que abren un editor sobre un
    ''' borrador existente no lo hacían.</para>
    ''' <para>El borrador ES el record y se comparte por REFERENCIA, así que con dos tomas sobre el
    ''' mismo objeto el editor de adentro muta el árbol que el de afuera muestra, su Cancel queda en
    ''' un no-op mudo y su OK se pierde. Las dos direcciones destruyen trabajo sin aviso.</para>
    ''' <para>⛔ Devuelve False en vez de TIRAR: la app corre con
    ''' <c>UnhandledExceptionMode.ThrowException</c> y estos gestos salen de handlers sin <c>Try</c>,
    ''' así que una excepción cerraría la app por algo que es un «no se puede ahora». Y el llamador
    ''' que no mire el resultado NO rompe nada: no se toma, no se edita.</para></summary>
    Friend Function Tomar(actual As TD, snapshotDeApertura As TD) As Boolean
        ' ⛔ La guarda va ANTES de soltar la toma anterior: si se rechaza, esta toma queda como
        ' estaba. Soltar primero y rechazar después dejaría al editor sin su propio borrador.
        If actual IsNot Nothing Then
            Dim fidNuevo = _idDe(actual)
            Dim esElMismoQueYaTengo As Boolean = (_actual IsNot Nothing AndAlso _idDe(_actual) = fidNuevo)
            If Not esElMismoQueYaTengo AndAlso Borradores.EstaTomado(fidNuevo) Then Return False
        End If
        ' La toma anterior de ESTA instancia se libera: cambiar de objetivo no deja el viejo tomado.
        If _actual IsNot Nothing Then Borradores.DesmarcarTomado(_idDe(_actual))
        _actual = actual
        _snapshot = snapshotDeApertura
        _registroPrevio = Nothing
        _base = Nothing
        If actual Is Nothing Then Return True
        Dim fid = _idDe(actual)
        Borradores.MarcarTomado(fid)
        _registroPrevio = _buscar(fid)
        Try
            _base = _construirBase(fid)
        Catch ex As Exception
            _base = Nothing
            Logger.Log("TomaDeBorrador.Tomar (línea de base): " & ex.ToString())
        End Try
        Return True
    End Function

    ''' <summary>CAMBIAR DE OBJETIVO: abandonar el anterior, tomar el nuevo y —si corresponde—
    ''' REGISTRARLO. Es la mitad de «TomarYVolcar» que NO es de la UI, y por eso vive acá.
    '''
    ''' <para>⛔⛔ EXISTE PORQUE UN TESTIGO NO PUEDE MEDIRLA ADENTRO DEL FORMULARIO. Cada editor
    ''' aceptaba con su propio OK, y todo OK corre validaciones que abren un <c>MessageBox</c>: un
    ''' modal CUELGA a un gate sin pump de mensajes. Con la decisión acá afuera, el gate la llama
    ''' directo — es el mismo movimiento que ya hicieron
    ''' <c>OutfitPicker_Form.PlanDeCierreDeListas</c> y
    ''' <c>ObtsPropertyEditor_Form.FilasPropiasDeValue1</c> por la misma razón.</para>
    '''
    ''' <para>⛔ Y LA MEDICIÓN QUE LO PIDIó: el editor de MSWP cambiaba de objetivo SIN registrarlo, así
    ''' que el llamador buscaba ese FormID, no lo encontraba, re-registraba el VIEJO y escribía el
    ''' NUEVO en su campo — el swap recién compuesto se perdía y un <c>0xFF</c> sin dueño llegaba al
    ''' .esp. Con la ley en UNA función, esa omisión es un mutante que muere.</para>
    '''
    ''' <para>⛔⛔ EL ORDEN IMPORTA Y ES ÉSTE: <b>primero la guarda, después el abandono</b>. Acá
    ''' estaba al revés y este mismo párrafo lo declaraba correcto — un rechazo devolvía False con el
    ''' objetivo viejo ya soltado y SIN MARCA, así que el editor seguía mostrando y editando un
    ''' borrador que otra ventana podía abrir en paralelo. Con la guarda adelante, un False significa
    ''' que no se tocó NADA.</para></summary>
    ''' <param name="registrar">False para un objetivo NUEVO en blanco: se toma pero NO se registra,
    ''' porque registrar no es inocuo — todo borrador sucio se emite al .esp, referenciado o no.</param>
    Friend Function CambiarObjetivo(nuevo As TD, snapshotDeApertura As TD, registrar As Boolean) As Boolean
        If nuevo Is Nothing Then Return False
        ' ⛔⛔ LA GUARDA VA ANTES DEL ABANDONO, y es la ley que `Tomar` ya trae escrita cuatro líneas
        ' más abajo: «soltar primero y rechazar después dejaría al editor sin su propio borrador».
        ' Acá estaba al revés, y el doc de esta función declaraba ese orden como si fuera la ley.
        '    Con el abandono primero, un rechazo dejaba al editor mostrando un objetivo YA dado de baja
        ' o restaurado —y, peor, SIN MARCA de tomado, porque `Abandonar` desmarca siempre—, con lo cual
        ' otra ventana lo podía abrir sobre el MISMO objeto: exactamente lo que esta clase existe para
        ' impedir. Ahora el rechazo es inocuo: no se tocó nada.
        Dim fidNuevo = _idDe(nuevo)
        If Not (_actual IsNot Nothing AndAlso _idDe(_actual) = fidNuevo) AndAlso
           Borradores.EstaTomado(fidNuevo) Then Return False
        Abandonar()
        If Not Tomar(nuevo, snapshotDeApertura) Then Return False
        If registrar Then _registrar(nuevo)
        Return True
    End Function

    ''' <summary>¿Quedó sucio el borrador después de volcarle los paneles? La LEY es
    ''' <see cref="Borradores.SucioContraLaBase"/>; acá sólo se le pasa si hay base, porque la
    ''' comparación la hace el llamador —es el único que sabe comparar SU tipo de borrador—.</summary>
    Friend Function Sucio(igualALaBase As Boolean) As Boolean
        Return Borradores.SucioContraLaBase(_base IsNot Nothing, igualALaBase)
    End Function

    ''' <summary>¿Cambiar a <paramref name="nuevo"/> DESTRUYE trabajo del usuario?
    ''' <para>⛔⛔ <b>EL CAMBIO DE OBJETIVO ES DESTRUCTIVO Y NO AVISABA.</b> <see cref="Abandonar"/>
    ''' aplica <c>Borradores.QueHacerAlAbandonar</c>, y sus dos ramas activas destruyen: al borrador
    ''' NUEVO lo DA DE BAJA, y al OVERRIDE adoptado le REPONE el snapshot de apertura. O sea que
    ''' apretar «Override existing…» con media hora de edición encima la tira sin una sola
    ''' pregunta — y el editor se ve igual después, porque enseguida muestra el objetivo nuevo.</para>
    ''' <para>⛔ NO ES UNA LEY NUEVA: la suciedad es la MISMA que ya decide
    ''' <c>Borradores.SucioContraLaBase</c> y que cada editor deja escrita en <c>IsModified</c> en
    ''' su <c>Commit</c>. Acá sólo se le agregan las dos condiciones que la vuelven una pregunta:
    ''' que HAYA objetivo tomado y que el nuevo sea OTRO.</para>
    ''' <para>⛔ Vive acá y no en los cinco <c>TomarYVolcar</c> porque es la mitad medible: un
    ''' testigo no puede correr un <c>MessageBox</c>, pero sí esta función. Mismo movimiento que
    ''' <see cref="CambiarObjetivo"/>.</para></summary>
    ''' <param name="actualEstaSucio">Si el objetivo ACTUAL tiene trabajo del usuario — el llamador es el único
    ''' que sabe leerlo de SU tipo de borrador. El editor de listas (LVLI) pasa lo que se escribió desde la toma
    ''' (<c>LeveledListEditor_Form.ResultCambiada</c>: su copia al tomar contra el record de ahora), que es exactamente lo que
    ''' <see cref="Abandonar"/> destruye: por decisión del usuario del 25-dic, una lista nueva sin tocar no pregunta. Los otros cuatro
    ''' (HDPT, MSWP, TXST, FLST) pasan <c>IsDirty</c>:
    ''' <para>⛔⛔ <c>IsDirty</c> (<c>IsNew OrElse IsModified</c>) y NO <c>IsModified</c> pelado: es el
    ''' MISMO predicado con el que el saver decide EMITIR. Con `IsModified` solo, el cartel y la
    ''' emisión discrepaban — un borrador nuevo con media hora de trabajo encima no preguntaba y se
    ''' escribía igual. Consecuencia aceptada en esos cuatro: un nuevo en blanco recién abierto también pregunta, que
    ''' es la dirección segura y la misma que ya fija <c>Borradores.SucioContraLaBase</c> (sin base ⇒
    ''' sucio).</para></param>
    Friend Function CambiarDestruyeTrabajo(nuevo As TD, actualEstaSucio As Boolean) As Boolean
        If _actual Is Nothing OrElse nuevo Is Nothing Then Return False
        If _idDe(_actual) = _idDe(nuevo) Then Return False
        Return actualEstaSucio
    End Function

    ''' <summary>SOLTAR la toma sin aplicar la ley: el borrador tomado dejó de existir por decisión
    ''' EXPLÍCITA del usuario (el «Delete / Revert…» del selector).
    ''' <para>⛔ Abandonar acá REPONDRÍA lo que el usuario acaba de borrar: la toma sigue teniendo su
    ''' snapshot, así que la ley diría «restaurar» y el override revertido volvería al registro —por
    ''' encima del <c>MarkRecordForRemoval</c> que el mismo gesto acaba de poner— y el guardado lo
    ''' emitiría. Soltar y abandonar son gestos distintos y por eso son dos métodos.</para>
    ''' <para>Después de esto, <see cref="Abandonar"/> es un no-op hasta la próxima <see cref="Tomar"/>.</para></summary>
    Friend Sub Soltar()
        If _actual IsNot Nothing Then Borradores.DesmarcarTomado(_idDe(_actual))
        _actual = Nothing
        _snapshot = Nothing
        _registroPrevio = Nothing
        _base = Nothing
    End Sub

    ''' <summary>Abandonar sin aceptar: aplica <see cref="Borradores.QueHacerAlAbandonar"/>.</summary>
    Friend Sub Abandonar()
        If _actual Is Nothing Then Return
        ' La marca se libera SIEMPRE, cualquiera sea la rama de la ley: si no, un abandono dejaría el
        ' FormID tomado para siempre y el editor no podría volver a abrirlo en toda la sesión.
        Borradores.DesmarcarTomado(_idDe(_actual))
        Dim aRestaurar As TD = Nothing
        Select Case Borradores.QueHacerAlAbandonar(_registroPrevio, _actual, _snapshot, aRestaurar)
            Case Borradores.AccionAlAbandonar.DarDeBaja
                _bajar(_idDe(_actual))
            Case Borradores.AccionAlAbandonar.Restaurar
                _registrar(aRestaurar)
            Case Else
                ' NoTocar: adoptamos el objeto que ya estaba registrado y su snapshot no existe. Dejarlo
                ' mutado es mejor que destruirlo — ver el caso 3 de la ley.
        End Select
    End Sub

End Class
