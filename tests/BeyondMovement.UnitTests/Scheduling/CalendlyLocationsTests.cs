using BeyondMovement.Modules.Scheduling.Calendly;
using BeyondMovement.Modules.Scheduling.Domain;

namespace BeyondMovement.UnitTests.Scheduling;

public class CalendlyLocationsTests
{
    [Theory]
    [InlineData("physical", DeliveryType.Online, DeliveryType.FaceToFace)]
    [InlineData("google_conference", DeliveryType.FaceToFace, DeliveryType.Online)]
    [InlineData("zoom", DeliveryType.FaceToFace, DeliveryType.Online)]            // scheduled event spelling
    [InlineData("zoom_conference", DeliveryType.FaceToFace, DeliveryType.Online)] // event type spelling
    [InlineData("gotomeeting", DeliveryType.FaceToFace, DeliveryType.Online)]
    [InlineData("microsoft_teams_conference", DeliveryType.FaceToFace, DeliveryType.Online)]
    [InlineData("ask_invitee", DeliveryType.FaceToFace, DeliveryType.FaceToFace)] // says neither: the link decides
    [InlineData(null, DeliveryType.Online, DeliveryType.Online)]
    public void Where_the_session_is_decides_its_type(string? kind, DeliveryType configured, DeliveryType expected) =>
        Assert.Equal(expected, CalendlyLocations.DeliveryFor(kind, configured));

    [Theory]
    [InlineData("zoom_conference", null, false)]
    [InlineData("google_conference", null, false)]
    [InlineData("inbound_call", null, false)]
    [InlineData("physical", "New Cairo", false)]
    [InlineData("physical", null, true)]
    [InlineData("ask_invitee", null, true)]
    [InlineData("outbound_call", null, true)]
    public void Only_a_place_the_athlete_must_name_needs_typing(string kind, string? hostLocation, bool needed) =>
        Assert.Equal(needed, CalendlyLocations.NeedsValue(new CalendlyLocationOption(kind, hostLocation)));

    [Theory]
    [InlineData("physical", true)]
    [InlineData("custom", true)]
    [InlineData("zoom_conference", false)]
    [InlineData("google_conference", false)]
    [InlineData("inbound_call", false)]
    public void Video_and_inbound_calls_send_the_kind_alone(string kind, bool takesValue) =>
        Assert.Equal(takesValue, CalendlyLocations.AcceptsValue(kind));
}
