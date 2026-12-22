using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SorayaGit.Migrations
{
    /// <inheritdoc />
    public partial class AddRequireSignedCommits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RequireSignedCommits",
                table: "BranchProtectionRules",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RequireSignedCommits",
                table: "BranchProtectionRules");
        }
    }
}
