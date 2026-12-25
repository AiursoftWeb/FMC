using System.ComponentModel.DataAnnotations;
using Aiursoft.Fmc.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.Fmc.Models.UsersViewModels;

public class DeleteViewModel : UiStackLayoutViewModel
{
    public DeleteViewModel()
    {
        PageTitle = "Delete User";
    }

    [Display(Name = "User")]
    public required User User { get; set; }
}
