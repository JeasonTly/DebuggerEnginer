using TestEngineer.Core.Models;

namespace TestEngineer.Desktop.ViewModels;

/// <summary>内核日志跟随模式下拉项（Mode 绑定 SelectedValue，Label 供界面显示）。</summary>
public sealed record KernelFollowModeOption(KernelLogFollowMode Mode, string Label);
