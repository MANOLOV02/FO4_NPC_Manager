Imports FO4_Base_Library
Imports FO4_Base_Library.Canon.CanonInterpretacion

''' <summary>Un complemento de armadura que se está editando y todavía no se guardó.
'''
''' <para>El borrador NO copia el record: LO ES. <see cref="Record"/> es el árbol de campos, y
''' editarlo es editar lo que se va a guardar. Antes esta clase repetía cada campo del record y
''' había que acordarse de volcarlos de un lado al otro al abrir el editor y al guardar; el campo
''' que alguien se olvidaba de copiar se perdía sin ruido.</para>
'''
''' <para>Lo único que agrega son los datos de AUTORÍA, que no viven en el record: si es nuevo o una
''' edición de uno existente, y si tiene cambios sin guardar.</para>
'''
''' <para>Dos formas:</para>
''' <list type="bullet">
''' <item><b>Nuevo</b>: el identificador es provisional (byte alto 0xFF) para que la armadura que lo
''' usa pueda referenciarlo antes de guardar; al guardar se le asigna el real y se reindexa.</item>
''' <item><b>Edición</b>: el identificador ES el real del record que se está sobrescribiendo.</item>
''' </list>
'''
''' <para>Los cambios de material que referencia pueden apuntar al identificador provisional de otro
''' borrador todavía sin guardar; al guardar se resuelven junto con él.</para></summary>
Public Class ArmaDraft

    ''' <summary>Prefijo del identificador de editor. Al guardar se le inyecta el nombre del archivo
    ''' destino, para que sea reconocible y no choque entre plugins.</summary>
    Public Const EditorIdPrefix As String = "npcm_ARMA_"

    ''' <summary>El record que se está editando. Todo lo que el usuario cambia va acá.</summary>
    Public Property Record As Canon.IArma

    ''' <summary>Nuevo: identificador provisional. Edición: el real del record original.</summary>
    Public Property FormID As UInteger

    ''' <summary>True = edita un record existente. False = uno nuevo.</summary>
    Public Property IsOverride As Boolean

    ''' <summary>Todavía no se escribió nunca.</summary>
    Public Property IsNew As Boolean = True

    ''' <summary>Ya se escribió antes y se volvió a editar.</summary>
    Public Property IsModified As Boolean = False

    ''' <summary>Cualquiera de las dos obliga a (re)escribirlo al guardar.</summary>
    Public ReadOnly Property IsDirty As Boolean
        Get
            Return IsNew OrElse IsModified
        End Get
    End Property

    '==============================================================================================
    ' Creación
    '==============================================================================================

    ''' <summary>Un complemento de armadura nuevo, vacío.</summary>
    Public Shared Function Nuevo(formID As UInteger, game As Canon.WbGame) As ArmaDraft
        Dim r = Canon.CanonRecords.ArmaNuevo(game)
        Borradores.ExigirRecord(r, "ARMA", $"the {game} format does not declare that record")
        Return New ArmaDraft With {.Record = r,
                                   .FormID = formID, .IsOverride = False, .IsNew = True}
    End Function

    ''' <summary>Una edición de un record que ya existe. Se trabaja sobre una COPIA: cancelar el
    ''' editor tiene que dejar el original como estaba.</summary>
    Public Shared Function Edicion(rec As PluginRecord, plugins As PluginManager) As ArmaDraft
        Borradores.ExigirPluginsNormalizados(plugins)
        If rec Is Nothing Then Return Nothing
        Dim abierto = Canon.CanonRecords.Arma(rec, plugins)
        If abierto Is Nothing Then Return Nothing
        Dim copia = abierto.Copia()
        Borradores.ExigirRecord(copia, "ARMA", "the copy of the record failed: null tree or context, or the signature does not match this view")
        Return New ArmaDraft With {.Record = copia, .FormID = rec.Header.FormID,
                                   .IsOverride = True, .IsNew = False}
    End Function

    ''' <summary>Un record NUEVO a partir de uno que ya existe (una plantilla). Igual que
    ''' <see cref="Edicion"/> —se trabaja sobre una COPIA con contexto propio— pero con identidad nueva.
    ''' <para>⛔ No se reconstruye campo por campo. Copiar el árbol trae TODO lo que el record tenía,
    ''' incluidos los campos que la app no modela y los que ningún editor muestra; enumerarlos a mano
    ''' garantiza que alguno falte, y el que falta no se nota hasta que alguien lo busca en el archivo.
    ''' En Skyrim, además, la construcción a mano normalizaba la plantilla de cuerpo de BODT a BOD2 y
    ''' perdía General Flags y Armor Type — el 85 % de los ARMA del juego.</para>
    ''' <para>El EditorID NO se toca acá: lo pone el editor, que es quien sabe si el usuario le dio uno
    ''' o hay que sintetizarlo.</para></summary>
    Public Shared Function Clon(rec As PluginRecord, plugins As PluginManager,
                                formIDNuevo As UInteger) As ArmaDraft
        Dim d = Edicion(rec, plugins)
        If d Is Nothing Then Return Nothing
        Return ClonDesdeCopia(d.Record, formIDNuevo)
    End Function

    ''' <summary>La cola COMÚN de todo clon: exigir la copia y darle identidad nueva. Gemela de la de
    ''' <c>ArmoDraft</c>; el porqué está allá.</summary>
    Private Shared Function ClonDesdeCopia(copia As Canon.IArma, formIDNuevo As UInteger) As ArmaDraft
        Borradores.ExigirRecord(copia, "ARMA", "the copy of the record failed: null tree or context, or the signature does not match this view")
        Dim d As New ArmaDraft With {.Record = copia, .FormID = formIDNuevo,
                                     .IsOverride = False, .IsNew = True}
        Borradores.ReidentificarComoClon(d.Record, formIDNuevo)
        Return d
    End Function

    ''' <summary>Un record NUEVO a partir de un BORRADOR PROPIO que el usuario ya está editando. Gemela
    ''' de <c>ArmoDraft.ClonDeBorrador</c>; el porqué —incluido por qué NO se le cambia la firma a
    ''' <see cref="Clon"/>— está allá.</summary>
    Public Shared Function ClonDeBorrador(origen As ArmaDraft, formIDNuevo As UInteger) As ArmaDraft
        If origen Is Nothing OrElse origen.Record Is Nothing Then
            Throw New ArgumentException(
                "ClonDeBorrador needs a draft WITH a record: without it there is no tree to copy and the " &
                "editor would open empty instead of with the copy the user asked for.", NameOf(origen))
        End If
        Return ClonDesdeCopia(origen.Record.Copia(), formIDNuevo)
    End Function

    '==============================================================================================
    ' Copiar y comparar
    '==============================================================================================

    Public Function Clone() As ArmaDraft
        ' ⛔ `Clone` es la TERCERA puerta: también CONSTRUYE un borrador, y `Copia()` puede
        ' devolver Nothing por los mismos tres caminos. Su resultado se registra en producción —
        ' `_openSnapshot = _draft.Clone()`, y `RevertOrDiscardCurrentDraft` lo vuelve a meter en el
        ' mapa que consultan el render y el guardado.
        Dim copiaClone = Record?.Copia()
        Borradores.ExigirRecord(copiaClone, "ARMA", "the copy of the record failed: null tree or context, or the signature does not match this view")
        Return New ArmaDraft With {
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
    Public Function ContentEquals(o As ArmaDraft) As Boolean
        If o Is Nothing Then Return False
        If Record Is Nothing OrElse o.Record Is Nothing Then Return Record Is o.Record
        Return Record.MismoContenido(o.Record)
    End Function

End Class
