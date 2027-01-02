Imports FO4_Base_Library

''' <summary>⛔⛔⛔ RONDA 20b (D2): DE DONDE SE LEEN LOS RECORDS DE UNA CADENA DE PLANTILLAS, Y CON QUE HOJA SE RESUELVE UNA
''' LISTA NIVELADA. Es la politica que comparten el guardado, el horneado y los tintes.
''' <para>Hasta la ronda 20a la escribian dos sedes por su cuenta: el guardado (`NpcOverrideSaver.FuenteDeTraitsParaGuardado`,
''' con el lector y la hoja del `SaveContext`) y el horneado (`NpcRecordOverlay.ResolveOverlaidNpcData`, que RE-PARSEABA del
''' plugin el record del NPC y el de cada eslabon). Con dos sedes el horneado no veia las ediciones de la sesion: el
''' render dibujaba con la raza editada de la plantilla y el `.nif`/`.dds` salian con la vieja (medido: medicion-d, d2).</para>
''' <para>⛔ La politica POR DEFECTO vive SOLO en <see cref="Resuelta"/>: sin lector, el parse del plugin; sin hoja, la de la
''' app sin pantalla (<c>NpcTemplateHelpers.HojaSinPantalla</c>). Quien construye una lectura dice lo que tiene y nada mas
''' (testigo: HerenciaAlDibujarGate G15-b).</para>
''' <para>⛔ Es parametro OBLIGATORIO de los consumidores, no `Optional ... = Nothing`: un Nothing ahi seria un centinela
''' que elige la politica en silencio, que es el error de la rev-48.</para></summary>
Public NotInheritable Class LecturaDeCadena

    ''' <summary>El orden de carga del que se parsea cuando no hay lector de sesion.</summary>
    Public PluginManager As PluginManager

    ''' <summary>FormID -> NPC. Nothing = el parse del plugin (<see cref="Resuelta"/>).</summary>
    Public Leer As Func(Of UInteger, NPC_Data)

    ''' <summary>Raiz de la cadena -> resolvedor de hoja de lista nivelada, (ranura, lista) -> hoja (pre-S7 paso 6d, rv6-09: la ranura
    ''' en la clave). Nothing (o que devuelva Nothing) = la politica sin pantalla (<see cref="Resuelta"/>).</summary>
    Public HojaPara As Func(Of UInteger, Func(Of NPC_TemplateCategory, UInteger, UInteger))

    ''' <summary>pre-S7 paso 6d (rv-82, RENDER == BAKE, decision del usuario del 5-dic; propuesta §2.10.4 «El horneado, el guardado y los
    ''' tintes con la misma eleccion que la vista»): raiz -> las elecciones de la vista con las que se camina su cadena (la hoja de cada
    ''' ranura y el List level, la legendaria anclada, la combinacion del Object Template con su contexto y la ropa), como el ancla inmutable
    ''' que ya las lleva (<see cref="NpcStateResolver.LeveledLeafPin"/>, armada por <c>LeveledLeafPin.DelEstado</c> desde el estado
    ''' publicado). Nothing (o que devuelva Nothing) = sin pantalla: la ley con los valores por omision (List level 1, sin legendaria).
    ''' La legendaria de la propuesta (`LegendariaPara`) es el campo <c>Legendaria</c> de esta misma ancla: un solo dueño.</summary>
    Friend EleccionesPara As Func(Of UInteger, NpcStateResolver.LeveledLeafPin)

    ''' <summary>The form is an ARMO, one being edited included (NpcStateResolver.PielOLaDeLaRaza). Nothing = by the load order.</summary>
    Public EsPrenda As Func(Of UInteger, Boolean)

    ''' <summary>⛔ LA UNICA SEDE DE LOS DEFAULTS: el lector, la hoja y las elecciones con los que se camina la cadena de
    ''' <paramref name="raiz"/>. <c>Elecciones</c> Nothing = sin pantalla; <c>Legendaria</c> = la LTPT anclada (0 = sin legendaria, y
    ''' siempre 0 sin pantalla: la legendaria es una variante que solo se elige a mano, P-LTPT).</summary>
    Friend Function Resuelta(raiz As UInteger) As (Leer As Func(Of UInteger, NPC_Data), Hoja As Func(Of NPC_TemplateCategory, UInteger, UInteger),
                                                   Legendaria As UInteger, Elecciones As NpcStateResolver.LeveledLeafPin)
        Dim pm = PluginManager
        Dim lector As Func(Of UInteger, NPC_Data) = Leer
        If lector Is Nothing Then lector = Function(f As UInteger) NpcRecordOverlay.GetParsedNpc(f, pm)
        Dim hoja As Func(Of NPC_TemplateCategory, UInteger, UInteger) = Nothing
        If HojaPara IsNot Nothing Then hoja = HojaPara(raiz)
        If hoja Is Nothing Then hoja = NpcTemplateHelpers.HojaSinPantalla(pm)
        Dim elecciones As NpcStateResolver.LeveledLeafPin = Nothing
        If EleccionesPara IsNot Nothing Then elecciones = EleccionesPara(raiz)
        Return (lector, hoja, If(elecciones Is Nothing, 0UI, elecciones.Legendaria), elecciones)
    End Function

End Class
