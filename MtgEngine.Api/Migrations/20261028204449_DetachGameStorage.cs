using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MtgEngine.Api.Migrations
{
    /// <summary>Detach retired game tables from the model without deleting saved data.</summary>
    public partial class DetachGameStorage : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The old tables remain as inert historical data. The model no longer maps them.
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // No schema was changed; the preceding model can use the preserved tables.
        }
    }
}
