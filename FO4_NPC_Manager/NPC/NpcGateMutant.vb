#If DEBUG Then
''' <summary>DEBUG ONLY (S5 F2.1): NPC Manager's own directed-mutant switch for Tools\CierreEnLoteNpcGate (--mode assembly / headpart-list),
''' which sets <see cref="Nombre"/> by reflection (as it reads the library's gate members): NPC Manager does not see the library's
''' Fo4GBufferConstants.GateMutantOn (Friend). One name at a time; Nothing = no mutant. Not in Release.</summary>
Friend Module NpcGateMutant
    ''' <summary>The mutant in force (Nothing = none). Written only by the gate.</summary>
    Friend Nombre As String

    ''' <summary>The mutant <paramref name="mutante"/> is in force.</summary>
    Friend Function Activo(mutante As String) As Boolean
        Return Nombre IsNot Nothing AndAlso String.Equals(Nombre, mutante, StringComparison.Ordinal)
    End Function
End Module
#End If
