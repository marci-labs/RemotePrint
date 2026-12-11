name: 功能建议
description: 提议一个新功能或改进
labels: ['enhancement']
body:
  - type: textarea
    id: problem
    attributes:
      label: 要解决什么问题？
      description: 描述当前遇到的痛点或缺失能力（而非解决方案）
      placeholder: 如「……」
    validations:
      required: true

  - type: textarea
    id: solution
    attributes:
      label: 期望的方案
      description: 你希望它怎么工作？（可留空——如果你不确定，描述清楚问题即可）

  - type: dropdown
    id: component
    attributes:
      label: 涉及组件
      options:
        - Client（Windows 客户端）
        - Server（服务端）
        - 打印 API（业务系统对接）
        - 安装包 / 部署
        - 其他
