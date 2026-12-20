Imports System.Collections.Concurrent

''' <summary>F1-H7 (propuesta_pre_s7.md §2.10.8, «un solo dueño de los datos de la carga»), medido: mientras corre la carga de un
''' <see cref="MainForm"/>, ningún lector de la interfaz lee el universo que esa carga escribe. Cada LECTOR (un manejador de evento, un
''' temporizador, una costura de arnés, una lambda que llega por Invoke / BeginInvoke o un callback que la biblioteca llama, que llega a
''' alguno de los miembros del universo) cuenta su entrada con <see cref="Tocado"/>; en un lector con guarda (PopulateNPCTree, la marca;
''' una costura que espera la carga), el contador va después de la guarda.
''' <para>La lista cerrada de lectores sale del censo hecho con el compilador (C:\RE-Tooling\docs\pre_s7_s7\scripts\censo_universo, modo
''' «lectores», salida out\paso2\censo_lectores.txt): el universo son los 54 miembros que la carga muta en el fuente de NPC Manager
''' (universo_npc_manager.tsv); la biblioteca queda fuera, con su frontera publicada (out\paso2\censo_universo.txt).</para>
''' <para>Sólo en Debug: <see cref="Tocado"/> y <see cref="PonerDuenoActual"/> llevan <c>Conditional("DEBUG")</c>; en Release el
''' compilador quita las llamadas y no queda ningún conteo.</para></summary>
Friend Module UniversoDeLaCarga

    ''' <summary>El dueño de un universo: la carga de un <see cref="MainForm"/> (si está en curso) y las entradas de lectores contadas.</summary>
    Friend NotInheritable Class Dueno
        Private ReadOnly _cargaEnCurso As Func(Of Boolean)
        Private ReadOnly _toques As New ConcurrentDictionary(Of String, Integer)(StringComparer.Ordinal)

        Friend Sub New(cargaEnCurso As Func(Of Boolean))
            _cargaEnCurso = cargaEnCurso
        End Sub

        Friend ReadOnly Property CargaEnCurso As Boolean
            Get
                Return _cargaEnCurso()
            End Get
        End Property

        Friend Sub Contar(lector As String)
            _toques.AddOrUpdate(lector, 1, Function(k, n) n + 1)
        End Sub

        ''' <summary>Las entradas contadas, por lector, en orden ordinal.</summary>
        Friend Function Toques() As IReadOnlyList(Of KeyValuePair(Of String, Integer))
            Return _toques.OrderBy(Function(kv) kv.Key, StringComparer.Ordinal).ToList()
        End Function
    End Class

    ''' <summary>El dueño cuya carga corre en este contexto de ejecución: lo pone <see cref="EnLaCarga"/> dentro de la tarea de la carga y
    ''' fluye a las tareas que ella lanza (el <c>Parallel.For</c> del parseo), porque un <c>AsyncLocal</c> viaja con el contexto.</summary>
    Private ReadOnly _cargaDeEsteContexto As New Threading.AsyncLocal(Of Dueno)

    ''' <summary>El dueño del universo de este proceso: el último <see cref="MainForm"/> construido (cada carga vuelve a escribir los
    ''' miembros compartidos). Los lectores de otros formularios (los editores) leen el universo de ese <see cref="MainForm"/>.</summary>
    Friend DuenoActual As Dueno

    <Conditional("DEBUG")>
    Friend Sub PonerDuenoActual(d As Dueno)
        DuenoActual = d
    End Sub

    ''' <summary>Marca este contexto de ejecución como el de la carga de <paramref name="d"/> hasta el <c>Dispose</c>.</summary>
    Friend Function EnLaCarga(d As Dueno) As IDisposable
        Dim antes = _cargaDeEsteContexto.Value
        _cargaDeEsteContexto.Value = d
        Return New Restaurar(antes)
    End Function

    Private NotInheritable Class Restaurar
        Implements IDisposable
        Private ReadOnly _antes As Dueno
        Friend Sub New(antes As Dueno)
            _antes = antes
        End Sub
        Public Sub Dispose() Implements IDisposable.Dispose
            _cargaDeEsteContexto.Value = _antes
        End Sub
    End Class

    ''' <summary>La entrada del lector <paramref name="lector"/>: se cuenta si la carga del dueño actual está en curso y este contexto no
    ''' es el de esa carga (un lector que la propia carga llama no es de la interfaz).</summary>
    <Conditional("DEBUG")>
    Friend Sub Tocado(lector As String)
        Dim d = DuenoActual
        If d Is Nothing OrElse Not d.CargaEnCurso Then Return
        If _cargaDeEsteContexto.Value Is d Then Return
        d.Contar(lector)
    End Sub
End Module
