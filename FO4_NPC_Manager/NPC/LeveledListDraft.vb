Imports FO4_Base_Library
Imports FO4_Base_Library.Canon.CanonInterpretacion

''' <summary>Una lista por nivel que se está armando y todavía no se guardó.
'''
''' <para>El borrador NO copia el record: LO ES. <see cref="Record"/> es el árbol de campos, y
''' editarlo es editar lo que se va a guardar. Antes esta clase repetía los campos del record y
''' había que acordarse de volcarlos al abrir el editor y al guardar.</para>
'''
''' <para>Deja que un atuendo referencie una ranura por nivel armada por el usuario, y que una lista
''' contenga otras listas. Lo único que agrega sobre el record son los datos de AUTORÍA.</para>
'''
''' <para>Un borrador nuevo arranca con un identificador provisional (byte alto 0xFF, el mismo
''' esquema que <see cref="OutfitDraft"/>, y sale del mismo contador para que no choquen). Al
''' guardar se le asigna el real y se reapuntan todas las referencias.</para></summary>
Public Class LeveledListDraft

    ''' <summary>Prefijo del identificador de editor. Al guardar se le inyecta el nombre del archivo
    ''' destino, para que sea reconocible y no choque entre plugins.</summary>
    Public Const EditorIdPrefix As String = "npcm_LVLI_"

    ''' <summary>El record que se está editando. Todo lo que el usuario cambia va acá.</summary>
    Public Property Record As Canon.ILvli

    ''' <summary>Nuevo: identificador provisional. Edición: el real del record original.</summary>
    Public Property FormID As UInteger

    ''' <summary>True = edita una lista existente y conserva su identificador real. False = una
    ''' nueva, con identificador provisional hasta que se guarde.</summary>
    Public Property IsOverride As Boolean = False

    ''' <summary>Todavía no se escribió nunca.</summary>
    Public Property IsNew As Boolean = True

    ''' <summary>Ya se escribió antes y se volvió a editar.</summary>
    Public Property IsModified As Boolean = False

    ''' <summary>Cualquiera de las dos obliga a (re)escribirla al guardar.</summary>
    Public ReadOnly Property IsDirty As Boolean
        Get
            Return IsNew OrElse IsModified
        End Get
    End Property

    '==============================================================================================
    ' Creación
    '==============================================================================================

    ''' <summary>Una lista nueva, vacía.</summary>
    Public Shared Function Nuevo(formID As UInteger, game As Canon.WbGame) As LeveledListDraft
        Dim r = Canon.CanonRecords.LvliNuevo(game)
        Borradores.ExigirRecord(r, "LVLI", $"the {game} format does not declare that record")
        Return New LeveledListDraft With {.Record = r,
                                          .FormID = formID, .IsOverride = False, .IsNew = True}
    End Function

    ''' <summary>Un borrador NUEVO con el CONTENIDO de otro record — «New from template…».
    ''' <para>⛔ Existe porque LVLI era la ÚNICA de las ocho clases con este gesto escrito INLINE en su
    ''' formulario, y en esta misma ola se creó <c>MswpDraft.Clon</c> con el argumento de que era la
    ''' única que faltaba. Un gesto que vive en el formulario no lo puede correr ningún testigo, y las
    ''' cuatro líneas que lo componen —FormID nuevo, <c>IsOverride=False</c>, <c>IsNew=True</c> y la
    ''' re-identificación— se olvidan de a una.</para>
    ''' <para>⛔ <c>ReidentificarComoClon</c> es la que saca lo que NO se clona (la identidad del
    ''' original). Sin ella el clon sale apuntando a sí mismo como override.</para></summary>
    Public Shared Function Clon(origen As LeveledListDraft, fidNuevo As UInteger) As LeveledListDraft
        If origen Is Nothing OrElse origen.Record Is Nothing OrElse fidNuevo = 0UI Then Return Nothing
        Dim d = origen.Clone()
        If d Is Nothing Then Return Nothing
        Borradores.ReidentificarComoClon(d.Record, fidNuevo)
        d.FormID = fidNuevo
        d.IsOverride = False
        d.IsNew = True
        d.IsModified = True
        Return d
    End Function

    ''' <summary>Una edición de una lista que ya existe. Se trabaja sobre una COPIA: cancelar el
    ''' editor tiene que dejar el original como estaba.
    ''' <para>Decisión del usuario del 11-dic (pre_s7\decisiones_usuario.md:157, «Guardar como la lee el juego»): una LVLO que no
    ''' trae 12 bytes entra al borrador como la lee el juego (<see cref="LeveledListLaw.BufferDelLectorDeLvlo"/>: el búfer de 12 bytes
    ''' del lector, re\rev6_53 y rev6-57), así que se guarda en 12 bytes y su FormID (el parcial de una LVLO de 5-7 bytes, completado
    ''' con ceros como lo completa el lector) es una referencia del árbol: se normaliza con los masters del archivo de origen (lo que
    ''' hace el juego, 0x1403136E0) y el guardado la remapea a los del plugin destino (WbWriter.EsReferencia /
    ''' ParaCadaReferencia, WbWriter.vb:272-289). Antes la copia del árbol conservaba la LVLO corta byte a byte, con el FormID
    ''' parcial en «Undescribed bytes», fuera del remapeo, y una LVLO de 0-1 bytes hacía perder el arreglo entero a la vista.</para></summary>
    Public Shared Function Edicion(rec As PluginRecord, plugins As PluginManager) As LeveledListDraft
        Borradores.ExigirPluginsNormalizados(plugins)
        If rec Is Nothing Then Return Nothing
        Dim abierto = Canon.CanonRecords.Lvli(ComoLaLeeElJuego(rec), plugins)
        If abierto Is Nothing Then Return Nothing
        Dim copia = abierto.Copia()
        Borradores.ExigirRecord(copia, "LVLI", "the copy of the record failed: null tree or context, or the signature does not match this view")
        Return New LeveledListDraft With {.Record = copia, .FormID = rec.Header.FormID,
                                          .IsOverride = True, .IsNew = False}
    End Function

    ''' <summary>El record con cada LVLO que no trae 12 bytes reemplazada por los 12 que deja el lector del juego
    ''' (<see cref="LeveledListLaw.BufferDelLectorDeLvlo"/>); el resto, tal cual y en su orden. Si todas traen 12, el mismo record.</summary>
    Private Shared Function ComoLaLeeElJuego(rec As PluginRecord) As PluginRecord
        If Not rec.Subrecords.Any(Function(s) s.Signature = "LVLO" AndAlso (s.Data Is Nothing OrElse s.Data.Length <> 12)) Then Return rec
        Return rec.ConSubrecords(rec.Subrecords.Select(
            Function(s) If(s.Signature = "LVLO", New SubrecordData With {.Signature = "LVLO", .Data = LeveledListLaw.BufferDelLectorDeLvlo(s.Data)}, s)))
    End Function

    '==============================================================================================
    ' Entradas
    '==============================================================================================

    ''' <summary>Decisión del usuario del 11-dic (pre_s7\decisiones_usuario.md:156, «No deja agregarla»): el juego guarda la cuenta de
    ''' entradas de una lista en UN byte (re\rev6_53\re.md §2: el alta FO4 0x1403173A0 / SSE 0x1401E8A60 hace
    ''' <c>inc byte [lista+0x29]</c>, FO4 0x1403175E5 / SSE 0x1401E8CB7; la entrada 256 la lleva a 0 y la lista queda sin entradas), así que una
    ''' lista admite 255.</summary>
    Public Const MaximoDeEntradas As Integer = 255

    ''' <summary>El aviso del editor cuando la lista ya tiene <see cref="MaximoDeEntradas"/> (la UI va en inglés).</summary>
    Public Function AvisoDeListaLlena() As String
        Return $"'{Record?.EditorID}' already has {MaximoDeEntradas} entries: the game does not support more than {MaximoDeEntradas} entries per leveled list (its entry count is one byte)."
    End Function

    ''' <summary>La lista admite una entrada más (<see cref="MaximoDeEntradas"/>).</summary>
    Public Function PuedeAgregarEntrada() As Boolean
#If DEBUG Then
        If NpcGateMutant.Activo("editor-sin-tope") Then Return Record IsNot Nothing
#End If
        Return Record IsNot Nothing AndAlso Record.LeveledListEntries.Count < MaximoDeEntradas
    End Function

    ''' <summary>LA ÚNICA puerta por la que el editor agrega una entrada: una vacía al final, o Nothing si la lista ya tiene
    ''' <see cref="MaximoDeEntradas"/> (quien llama muestra <see cref="AvisoDeListaLlena"/>).</summary>
    Public Function AgregarEntrada() As Canon.ILvli_LeveledListEntries
        If Not PuedeAgregarEntrada() Then Return Nothing
        Return Record.AgregarLeveledListEntries()
    End Function

    '==============================================================================================
    ' Copiar y comparar
    '==============================================================================================

    Public Function Clone() As LeveledListDraft
        ' ⛔ `Clone` es la TERCERA puerta: también CONSTRUYE un borrador, y `Copia()` puede devolver
        ' Nothing por los mismos tres caminos. En ARMA, ARMO y MSWP su resultado se registra en
        ' producción (`_openSnapshot`, que `RevertOrDiscardCurrentDraft` vuelve a meter en el mapa que
        ' consultan el render y el guardado). Acá el llamador es `OutfitPicker_Form.SnapshotAntesDeMutar`,
        ' que guarda el estado de APERTURA de una lista preexistente para revertirla si el diálogo se
        ' cancela — el mismo gesto, por la misma puerta. Por eso la guarda: un borrador sin record no es
        ' un borrador, y el que restaura no puede recibir uno vacío.
        Dim copiaClone = Record?.Copia()
        Borradores.ExigirRecord(copiaClone, "LVLI", "the copy of the record failed: null tree or context, or the signature does not match this view")
        Return New LeveledListDraft With {
            .Record = copiaClone,
            .FormID = FormID,
            .IsOverride = IsOverride,
            .IsNew = IsNew,
            .IsModified = IsModified
        }
    End Function

    ''' <summary>Mismo contenido que <paramref name="o"/>, sin mirar identidad ni estado.
    ''' <para>Se compara por los bytes que produciría cada uno. Comparar campo por campo obliga a
    ''' acordarse de todos, y el que se olvida es justo el que después aparece como "editado" sin que
    ''' nadie lo haya tocado.</para></summary>
    Public Function ContentEquals(o As LeveledListDraft) As Boolean
        If o Is Nothing Then Return False
        If Record Is Nothing OrElse o.Record Is Nothing Then Return Record Is o.Record
        Return Record.MismoContenido(o.Record)
    End Function

End Class
